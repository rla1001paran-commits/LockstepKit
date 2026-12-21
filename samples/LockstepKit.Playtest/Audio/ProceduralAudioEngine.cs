using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace LockstepKit.Playtest.Audio
{
    public enum SfxKind : byte
    {
        UiClick = 0,
        CmdMove = 1,
        CmdAttack = 2,
        BuildPlace = 3,
        BuildError = 4,
        BuildComplete = 5,
        Stimpack = 6,
        SiegeMorph = 7,
        Gunfire = 8,
        Laser = 9,
        Flame = 10,
        Explosion = 11,
        Spine = 12,
        Storm = 13,
        Heal = 14,
        UnitDeath = 15,
        BuildingExplosion = 16,
        Victory = 17,
        Defeat = 18,
    }

    /// <summary>
    /// 외부 오디오 파일·외부 라이브러리 0바이트 — 순수 C# 실시간 PCM 합성기 + Windows 내장 winmm.dll 스테레오 믹서.
    /// - 3종족(테란·프로토스·저그) 실시간 프로시저럴 BGM (스테레오 딜레이 에코 포함)
    /// - 최대 24보이스 동시 스테레오 패닝·거리 감쇠 SFX (가우스총·시즈포·스톰·화염·러커·힐·건설·UI 등 19종)
    /// - 100% 클라이언트 표현 계층 전용 (락스텝 시뮬레이션/해시/리플레이 결정론에 영향 없음)
    /// </summary>
    public sealed class ProceduralAudioEngine : IDisposable
    {
        private const int SampleRate = 22050;
        private const int Channels = 2;
        private const int BufferFrames = 1024; // ~46.4ms/버퍼 × 4링 = ~185ms 안정 버퍼
        private const int BufferCount = 4;
        private const int MaxVoices = 24;
        private const float TwoPi = (float)(Math.PI * 2.0);

        private struct Voice
        {
            public bool Active;
            public SfxKind Kind;
            public float Age;
            public float Duration;
            public float Phase;
            public float Phase2;
            public float Gain;
            public float PanL;
            public float PanR;
            public float LpState;
            public float BpState;
            public float PitchMul;
        }

        private readonly object _voiceLock = new object();
        private readonly Voice[] _voices = new Voice[MaxVoices];
        private readonly long[] _lastTriggerTickMs = new long[20];
        private uint _noiseSeed = 0x12345678u;

        // 실시간 스테레오 에코 딜레이 라인 (BGM 공간감)
        private const int DelayLenL = 4851; // ~220ms
        private const int DelayLenR = 7276; // ~330ms
        private readonly float[] _delayL = new float[DelayLenL];
        private readonly float[] _delayR = new float[DelayLenR];
        private int _delayIdxL;
        private int _delayIdxR;

        // BGM 시퀀서 상태
        private double _bgmTime;
        private double _stepAccum;
        private int _stepIndex;
        private float _padPhase0, _padPhase1, _padPhase2, _padPhase3;
        private float _bassPhase, _leadPhase, _leadPhase2, _kickPhase;
        private float _bassEnv, _leadEnv, _kickEnv, _snareEnv, _hatEnv;
        private float _bassFreq = 73.42f;
        private float _leadFreq = 293.66f;
        private float _kickFreq = 120f;
        private float _padLpL, _padLpR, _leadLp, _snareLp;
        private float _bgmFade = 1f;

        // 실시간 공유 파라미터 (volatile)
        private volatile int _raceTheme = (int)RaceKind.Terran;
        private volatile bool _bgmEnabled = true;
        private volatile bool _sfxEnabled = true;
        private volatile bool _paused;
        private volatile float _combatIntensity;
        private volatile bool _stop;

        // WinMM 스트리밍 핸들
        private IntPtr _hWaveOut = IntPtr.Zero;
        private AutoResetEvent _waveEvent;
        private Thread _audioThread;
        private byte[][] _pcmBuffers;
        private GCHandle[] _pcmHandles;
        private GCHandle[] _hdrHandles;
        private WAVEHDR[] _headers;
        private bool _disposed;

        public bool IsAvailable => _hWaveOut != IntPtr.Zero;
        public bool BgmEnabled { get => _bgmEnabled; set => _bgmEnabled = value; }
        public bool SfxEnabled { get => _sfxEnabled; set => _sfxEnabled = value; }
        public bool IsMuted => !_bgmEnabled && !_sfxEnabled;

        public ProceduralAudioEngine()
        {
            TryInitializeWaveOut();
        }

        public void SetRaceTheme(RaceKind race) => _raceTheme = (int)race;
        public void SetPaused(bool paused) => _paused = paused;
        public void SetCombatIntensity(float intensity01)
            => _combatIntensity = Math.Max(0f, Math.Min(1f, intensity01));

        public void ToggleMuteAll()
        {
            if (_bgmEnabled || _sfxEnabled) { _bgmEnabled = false; _sfxEnabled = false; }
            else { _bgmEnabled = true; _sfxEnabled = true; }
        }

        public void ToggleBgm() => _bgmEnabled = !_bgmEnabled;
        public void ToggleSfx() => _sfxEnabled = !_sfxEnabled;

        /// <summary>효과음 재생 (pan: -1 좌 ~ +1 우, volume: 0..1).</summary>
        public void PlaySfx(SfxKind kind, float volume = 0.8f, float pan = 0f)
        {
            if (!_sfxEnabled || _hWaveOut == IntPtr.Zero || volume <= 0.02f) return;

            int kIdx = (int)kind;
            long nowMs = Environment.TickCount64;
            int cooldownMs = GetMinIntervalMs(kind);

            lock (_voiceLock)
            {
                if (kIdx < _lastTriggerTickMs.Length && nowMs - _lastTriggerTickMs[kIdx] < cooldownMs)
                    return;
                if (kIdx < _lastTriggerTickMs.Length)
                    _lastTriggerTickMs[kIdx] = nowMs;

                int slot = -1;
                float oldestAge = -1f;
                for (int i = 0; i < MaxVoices; i++)
                {
                    if (!_voices[i].Active) { slot = i; break; }
                    if (_voices[i].Age > oldestAge) { oldestAge = _voices[i].Age; slot = i; }
                }
                if (slot < 0) return;

                float clampedPan = Math.Max(-0.85f, Math.Min(0.85f, pan));
                float vol = Math.Max(0.05f, Math.Min(1.2f, volume));
                float panL = (float)Math.Sqrt(0.5 * (1.0 - clampedPan));
                float panR = (float)Math.Sqrt(0.5 * (1.0 + clampedPan));

                // 미세한 피치 변화로 동일 효과음 반복 시 기계적 단조로움 제거
                float jitter = 0.94f + (NextNoise01() * 0.12f);

                _voices[slot] = new Voice
                {
                    Active = true,
                    Kind = kind,
                    Age = 0f,
                    Duration = GetDurationSec(kind),
                    Phase = 0f,
                    Phase2 = 0f,
                    Gain = vol,
                    PanL = panL,
                    PanR = panR,
                    LpState = 0f,
                    BpState = 0f,
                    PitchMul = jitter,
                };
            }
        }

        private static int GetMinIntervalMs(SfxKind kind)
        {
            switch (kind)
            {
                case SfxKind.Gunfire: return 55;
                case SfxKind.Laser: return 65;
                case SfxKind.Flame: return 95;
                case SfxKind.Explosion: return 90;
                case SfxKind.Spine: return 95;
                case SfxKind.Storm: return 150;
                case SfxKind.Heal: return 140;
                case SfxKind.UnitDeath: return 75;
                case SfxKind.BuildingExplosion: return 120;
                default: return 35;
            }
        }

        private static float GetDurationSec(SfxKind kind)
        {
            switch (kind)
            {
                case SfxKind.UiClick: return 0.065f;
                case SfxKind.CmdMove: return 0.13f;
                case SfxKind.CmdAttack: return 0.17f;
                case SfxKind.BuildPlace: return 0.20f;
                case SfxKind.BuildError: return 0.22f;
                case SfxKind.BuildComplete: return 0.42f;
                case SfxKind.Stimpack: return 0.34f;
                case SfxKind.SiegeMorph: return 0.45f;
                case SfxKind.Gunfire: return 0.11f;
                case SfxKind.Laser: return 0.17f;
                case SfxKind.Flame: return 0.30f;
                case SfxKind.Explosion: return 0.52f;
                case SfxKind.Spine: return 0.26f;
                case SfxKind.Storm: return 0.60f;
                case SfxKind.Heal: return 0.28f;
                case SfxKind.UnitDeath: return 0.22f;
                case SfxKind.BuildingExplosion: return 0.78f;
                case SfxKind.Victory: return 1.40f;
                case SfxKind.Defeat: return 1.35f;
                default: return 0.20f;
            }
        }

        #region WinMM 스트리밍 초기화 & 스레드 루프

        private void TryInitializeWaveOut()
        {
            try
            {
                var fmt = new WAVEFORMATEX
                {
                    wFormatTag = 1, // PCM
                    nChannels = Channels,
                    nSamplesPerSec = SampleRate,
                    wBitsPerSample = 16,
                    nBlockAlign = (ushort)(Channels * 2),
                    nAvgBytesPerSec = SampleRate * Channels * 2,
                    cbSize = 0
                };

                _waveEvent = new AutoResetEvent(false);
                int rc = waveOutOpen(
                    out _hWaveOut,
                    unchecked((uint)-1), // WAVE_MAPPER
                    ref fmt,
                    _waveEvent.SafeWaitHandle.DangerousGetHandle(),
                    IntPtr.Zero,
                    CALLBACK_EVENT);

                if (rc != 0 || _hWaveOut == IntPtr.Zero)
                {
                    _hWaveOut = IntPtr.Zero;
                    _waveEvent.Dispose();
                    _waveEvent = null;
                    return;
                }

                int byteLen = BufferFrames * Channels * 2;
                _pcmBuffers = new byte[BufferCount][];
                _pcmHandles = new GCHandle[BufferCount];
                _headers = new WAVEHDR[BufferCount];
                _hdrHandles = new GCHandle[BufferCount];

                for (int i = 0; i < BufferCount; i++)
                {
                    _pcmBuffers[i] = new byte[byteLen];
                    _pcmHandles[i] = GCHandle.Alloc(_pcmBuffers[i], GCHandleType.Pinned);
                    _headers[i] = new WAVEHDR
                    {
                        lpData = _pcmHandles[i].AddrOfPinnedObject(),
                        dwBufferLength = (uint)byteLen,
                        dwFlags = 0,
                    };
                    _hdrHandles[i] = GCHandle.Alloc(_headers[i], GCHandleType.Pinned);
                    waveOutPrepareHeader(_hWaveOut, _hdrHandles[i].AddrOfPinnedObject(), (uint)Marshal.SizeOf<WAVEHDR>());
                }

                _audioThread = new Thread(AudioLoop)
                {
                    IsBackground = true,
                    Priority = ThreadPriority.AboveNormal,
                    Name = "LockstepKit-ProceduralAudio"
                };
                _audioThread.Start();
            }
            catch
            {
                CleanupWaveOut();
            }
        }

        private void AudioLoop()
        {
            try
            {
                // 초기 4버퍼 모두 채워서 즉시 재생 시작
                for (int i = 0; i < BufferCount && !_stop; i++)
                {
                    FillBuffer(_pcmBuffers[i]);
                    waveOutWrite(_hWaveOut, _hdrHandles[i].AddrOfPinnedObject(), (uint)Marshal.SizeOf<WAVEHDR>());
                }

                while (!_stop)
                {
                    _waveEvent.WaitOne(40);
                    if (_stop) break;

                    for (int i = 0; i < BufferCount && !_stop; i++)
                    {
                        IntPtr pHdr = _hdrHandles[i].AddrOfPinnedObject();
                        uint flags = (uint)Marshal.ReadInt32(pHdr, OffsetFlags);
                        if ((flags & WHDR_DONE) != 0)
                        {
                            FillBuffer(_pcmBuffers[i]);
                            waveOutWrite(_hWaveOut, pHdr, (uint)Marshal.SizeOf<WAVEHDR>());
                        }
                    }
                }
            }
            catch
            {
                // 장치 해제/수면 전환 시 조용히 종료
            }
        }

        private void FillBuffer(byte[] pcm)
        {
            const float dt = 1f / SampleRate;
            bool bgmOn = _bgmEnabled;
            bool sfxOn = _sfxEnabled;
            bool paused = _paused;
            int race = _raceTheme;
            float combat = _combatIntensity;

            float targetBgmGain = bgmOn ? (paused ? 0.14f : 0.34f) : 0f;

            for (int f = 0; f < BufferFrames; f++)
            {
                _bgmFade += (targetBgmGain - _bgmFade) * 0.0025f;

                float outL = 0f;
                float outR = 0f;

                // 1) 실시간 프로시저럴 3종족 BGM 합성
                if (_bgmFade > 0.001f)
                {
                    SynthesizeBgmSample(dt, race, combat, out float bL, out float bR);
                    outL += bL * _bgmFade;
                    outR += bR * _bgmFade;
                }
                else
                {
                    _bgmTime += dt;
                }

                // 2) 폴리포닉 스테레오 SFX 믹싱
                if (sfxOn)
                {
                    MixVoicesSample(dt, ref outL, ref outR);
                }

                // 3) 소프트 리미터 (클리핑 방지, 아날로그 느낌 포화)
                outL = SoftClip(outL * 0.92f);
                outR = SoftClip(outR * 0.92f);

                short sL = (short)(outL * 32700f);
                short sR = (short)(outR * 32700f);
                int bi = f * 4;
                pcm[bi] = (byte)(sL & 0xFF);
                pcm[bi + 1] = (byte)((sL >> 8) & 0xFF);
                pcm[bi + 2] = (byte)(sR & 0xFF);
                pcm[bi + 3] = (byte)((sR >> 8) & 0xFF);
            }
        }

        #endregion

        #region 3종족 프로시저럴 BGM 합성기

        // MIDI 노트 → 주파수(Hz)
        private static float MidiToHz(int midi) => 440f * (float)Math.Pow(2.0, (midi - 69) / 12.0);

        // 테란: D Dorian 스페이스-웨스턴 / 인더스트리얼 록 (64스텝 = 4마디 × 16분음표)
        private static readonly int[] TerranBassRoots = { 38, 36, 34, 33 }; // D2, C2, Bb1, A1
        private static readonly int[,] TerranChords =
        {
            { 50, 57, 60, 65 }, // Dm7
            { 48, 55, 60, 64 }, // C
            { 46, 53, 57, 62 }, // Bbmaj7
            { 45, 52, 57, 62 }, // A7sus4
        };
        private static readonly int[] TerranArp =
        {
            62, -1, 69, -1, 65, 64, 62, -1, 60, -1, 62, 65, 64, -1, 57, -1,
            60, -1, 67, -1, 64, 62, 60, -1, 57, -1, 60, 64, 62, -1, 55, -1,
            58, -1, 65, -1, 62, 60, 58, -1, 57, -1, 62, 65, 69, -1, 65, -1,
            64, -1, 62, -1, 57, -1, 60, 62, 64, -1, 69, -1, 64, -1, -1, -1,
        };

        // 프로토스: E Aeolian/Phrygian 장엄한 에테리얼 신스 & 벨
        private static readonly int[] ProtossBassRoots = { 40, 41, 43, 38 }; // E2, F2, G2, D2
        private static readonly int[,] ProtossChords =
        {
            { 52, 59, 64, 67 }, // Em
            { 53, 60, 64, 69 }, // Fmaj7
            { 55, 62, 67, 71 }, // G
            { 50, 57, 62, 66 }, // D
        };
        private static readonly int[] ProtossArp =
        {
            76, -1, -1, 79, -1, -1, 74, -1, 71, -1, -1, -1, 76, -1, -1, -1,
            77, -1, -1, 81, -1, -1, 76, -1, 72, -1, -1, -1, 74, -1, -1, -1,
            79, -1, -1, 83, -1, -1, 79, -1, 74, -1, -1, -1, 71, -1, -1, -1,
            74, -1, -1, 78, -1, -1, 74, -1, 69, -1, -1, -1, -1, -1, -1, -1,
        };

        // 저그: C# Phrygian 다크 오가닉 펄싱 인더스트리얼
        private static readonly int[] ZergBassRoots = { 37, 38, 37, 32 }; // C#2, D2, C#2, G#1
        private static readonly int[,] ZergChords =
        {
            { 49, 56, 61, 64 }, // C#m
            { 50, 57, 61, 65 }, // Dmaj7(#11) dark tension
            { 49, 55, 61, 64 }, // C#dim-ish
            { 44, 51, 56, 60 }, // G#
        };
        private static readonly int[] ZergArp =
        {
            49, -1, 56, 50, -1, 49, -1, 55, 49, -1, 56, 57, -1, 56, 50, -1,
            50, -1, 57, 50, -1, 56, -1, 50, 49, -1, 50, -1, 56, -1, 50, -1,
            49, -1, 55, 49, -1, 61, -1, 56, 50, -1, 49, -1, 55, -1, 49, -1,
            44, -1, 51, 56, -1, 50, -1, 49, 44, -1, -1, 56, -1, 50, -1, -1,
        };

        private void SynthesizeBgmSample(float dt, int race, float combat, out float outL, out float outR)
        {
            _bgmTime += dt;
            double bpm = race == (int)RaceKind.Protoss ? 86.0 : (race == (int)RaceKind.Zerg ? 114.0 : 106.0);
            double stepDur = 60.0 / (bpm * 4.0); // 16분음표
            _stepAccum += dt;
            if (_stepAccum >= stepDur)
            {
                _stepAccum -= stepDur;
                TriggerBgmStep(_stepIndex, race, combat);
                _stepIndex = (_stepIndex + 1) & 63;
            }

            int bar = (_stepIndex >> 4) & 3;
            int[,] chords = race == (int)RaceKind.Protoss ? ProtossChords : (race == (int)RaceKind.Zerg ? ZergChords : TerranChords);

            // 1) 패드 코드 (부드러운 디튠 삼각/톱니파 + 느린 LFO 로우패스)
            float f0 = MidiToHz(chords[bar, 0]);
            float f1 = MidiToHz(chords[bar, 1]);
            float f2 = MidiToHz(chords[bar, 2]);
            float f3 = MidiToHz(chords[bar, 3]);

            _padPhase0 = WrapPhase(_padPhase0 + TwoPi * f0 * dt);
            _padPhase1 = WrapPhase(_padPhase1 + TwoPi * (f1 * 1.003f) * dt);
            _padPhase2 = WrapPhase(_padPhase2 + TwoPi * (f2 * 0.997f) * dt);
            _padPhase3 = WrapPhase(_padPhase3 + TwoPi * (f3 * 1.002f) * dt);

            float padRawL = (Tri(_padPhase0) + Saw(_padPhase1) * 0.45f + Tri(_padPhase2) * 0.65f) * 0.22f;
            float padRawR = (Tri(_padPhase0) + Tri(_padPhase1) * 0.65f + Saw(_padPhase3) * 0.45f) * 0.22f;
            float padCut = (race == (int)RaceKind.Zerg ? 0.06f : 0.09f) + 0.04f * (float)Math.Sin(_bgmTime * 0.45) + combat * 0.04f;
            _padLpL += (padRawL - _padLpL) * padCut;
            _padLpR += (padRawR - _padLpR) * padCut;

            // 2) 베이스라인 (묵직한 서브 사인 + 따뜻한 배음)
            _bassPhase = WrapPhase(_bassPhase + TwoPi * _bassFreq * dt);
            float bassSig = ((float)Math.Sin(_bassPhase) * 0.72f + Tri(_bassPhase * 2f) * 0.28f) * _bassEnv * 0.42f;
            _bassEnv *= race == (int)RaceKind.Protoss ? 0.9996f : 0.9991f;

            // 3) 멜로디 / 아르페지오 리드 (종족별 음색 분화)
            _leadPhase = WrapPhase(_leadPhase + TwoPi * _leadFreq * dt);
            float leadRaw;
            if (race == (int)RaceKind.Protoss)
            {
                // 프로토스: 맑은 FM 벨 차임
                _leadPhase2 = WrapPhase(_leadPhase2 + TwoPi * (_leadFreq * 2.0f) * dt);
                leadRaw = (float)Math.Sin(_leadPhase + 1.4f * _leadEnv * (float)Math.Sin(_leadPhase2)) * _leadEnv * 0.34f;
                _leadEnv *= 0.99935f;
            }
            else if (race == (int)RaceKind.Zerg)
            {
                // 저그: 어두운 FM 오가닉 신스 오스티나토
                _leadPhase2 = WrapPhase(_leadPhase2 + TwoPi * (_leadFreq * 1.5f) * dt);
                leadRaw = (float)Math.Sin(_leadPhase + 2.2f * _leadEnv * (float)Math.Sin(_leadPhase2)) * _leadEnv * 0.30f;
                _leadEnv *= 0.9988f;
            }
            else
            {
                // 테란: 따뜻한 일렉기타/플럭 필터 톱니파
                float raw = (Saw(_leadPhase) * 0.65f + Tri(_leadPhase * 2f) * 0.35f);
                float cut = 0.08f + _leadEnv * 0.36f;
                _leadLp += (raw - _leadLp) * cut;
                leadRaw = _leadLp * _leadEnv * 0.38f;
                _leadEnv *= 0.9989f;
            }

            // 4) 드럼 / 퍼커션 (전투 강도에 따라 리듬감 상승)
            float drumGain = 0.45f + combat * 0.42f;
            float kick = 0f;
            if (_kickEnv > 0.002f)
            {
                _kickFreq = 42f + (_kickFreq - 42f) * 0.992f;
                _kickPhase = WrapPhase(_kickPhase + TwoPi * _kickFreq * dt);
                kick = (float)Math.Sin(_kickPhase) * _kickEnv * 0.48f * drumGain;
                _kickEnv *= 0.9968f;
            }

            float snare = 0f;
            if (_snareEnv > 0.002f)
            {
                float n = NextNoiseSigned();
                _snareLp += (n - _snareLp) * 0.35f;
                snare = _snareLp * _snareEnv * 0.28f * drumGain;
                _snareEnv *= 0.9955f;
            }

            float hat = 0f;
            if (_hatEnv > 0.002f)
            {
                float n = NextNoiseSigned();
                hat = (n - _snareLp) * _hatEnv * 0.12f * drumGain;
                _hatEnv *= 0.988f;
            }

            float dryL = _padLpL + bassSig + leadRaw * 0.85f + kick + snare * 0.9f + hat * 0.6f;
            float dryR = _padLpR + bassSig + leadRaw * 0.65f + kick + snare * 1.1f + hat * 1.2f;

            // 5) 스테레오 딜레이 에코 (공간감 부여)
            float dL = _delayL[_delayIdxL];
            float dR = _delayR[_delayIdxR];
            _delayL[_delayIdxL] = dryL * 0.32f + dR * 0.28f;
            _delayR[_delayIdxR] = dryR * 0.32f + dL * 0.28f;
            if (++_delayIdxL >= DelayLenL) _delayIdxL = 0;
            if (++_delayIdxR >= DelayLenR) _delayIdxR = 0;

            outL = dryL + dL * 0.42f;
            outR = dryR + dR * 0.42f;
        }

        private void TriggerBgmStep(int step, int race, float combat)
        {
            int bar = (step >> 4) & 3;
            int sub = step & 15;

            int[] roots = race == (int)RaceKind.Protoss ? ProtossBassRoots : (race == (int)RaceKind.Zerg ? ZergBassRoots : TerranBassRoots);
            int[] arp = race == (int)RaceKind.Protoss ? ProtossArp : (race == (int)RaceKind.Zerg ? ZergArp : TerranArp);

            // 베이스 트리거
            if (sub == 0 || (race != (int)RaceKind.Protoss && (sub == 6 || sub == 10 || sub == 14)))
            {
                int note = roots[bar] + (sub == 14 ? 7 : 0);
                _bassFreq = MidiToHz(note);
                _bassEnv = sub == 0 ? 1.0f : 0.62f;
            }

            // 멜로디/아르페지오 트리거
            int arpNote = arp[step];
            if (arpNote > 0)
            {
                _leadFreq = MidiToHz(arpNote);
                _leadEnv = (sub % 4 == 0) ? 0.95f : 0.70f;
            }

            // 리듬 트리거
            if (race == (int)RaceKind.Protoss)
            {
                if (sub == 0 || (combat > 0.25f && sub == 8)) { _kickFreq = 95f; _kickEnv = 0.72f; }
                if (combat > 0.35f && (sub == 4 || sub == 12)) { _hatEnv = 0.45f; }
            }
            else if (race == (int)RaceKind.Zerg)
            {
                if (sub == 0 || sub == 3 || sub == 8 || sub == 11) { _kickFreq = 105f; _kickEnv = 0.85f; }
                if (sub == 6 || sub == 14) { _snareEnv = 0.65f; }
                if (sub % 2 == 1) { _hatEnv = 0.40f + combat * 0.35f; }
            }
            else // Terran
            {
                if (sub == 0 || sub == 8 || (sub == 10 && combat > 0.2f)) { _kickFreq = 135f; _kickEnv = 0.90f; }
                if (sub == 4 || sub == 12) { _snareEnv = 0.75f; }
                if (sub % 2 == 0) { _hatEnv = (sub % 4 == 2) ? 0.55f : 0.28f; }
            }
        }

        #endregion

        #region 폴리포닉 스테레오 SFX 합성기 (19종)

        private void MixVoicesSample(float dt, ref float outL, ref float outR)
        {
            lock (_voiceLock)
            {
                for (int i = 0; i < MaxVoices; i++)
                {
                    if (!_voices[i].Active) continue;
                    ref var v = ref _voices[i];
                    float t = v.Age;
                    float u = t / v.Duration;
                    if (u >= 1f) { v.Active = false; continue; }

                    float s = SynthesizeVoiceSample(ref v, dt, t, u);
                    float g = s * v.Gain;
                    outL += g * v.PanL;
                    outR += g * v.PanR;
                    v.Age += dt;
                }
            }
        }

        private float SynthesizeVoiceSample(ref Voice v, float dt, float t, float u)
        {
            float env = 1f - u;
            float pm = v.PitchMul;

            switch (v.Kind)
            {
                case SfxKind.UiClick:
                {
                    float freq = (1280f + 420f * (1f - u)) * pm;
                    v.Phase = WrapPhase(v.Phase + TwoPi * freq * dt);
                    return (float)Math.Sin(v.Phase) * env * env * 0.42f;
                }
                case SfxKind.CmdMove:
                {
                    float freq = (u < 0.45f ? 520f : 700f) * pm;
                    v.Phase = WrapPhase(v.Phase + TwoPi * freq * dt);
                    return Tri(v.Phase) * env * 0.38f;
                }
                case SfxKind.CmdAttack:
                {
                    float freq = (u < 0.42f ? 780f : 560f) * pm;
                    v.Phase = WrapPhase(v.Phase + TwoPi * freq * dt);
                    return (Saw(v.Phase) * 0.45f + (float)Math.Sin(v.Phase) * 0.55f) * env * 0.42f;
                }
                case SfxKind.BuildPlace:
                {
                    float freq = (190f - 110f * u) * pm;
                    v.Phase = WrapPhase(v.Phase + TwoPi * freq * dt);
                    float thud = (float)Math.Sin(v.Phase) * env * env;
                    float click = u < 0.25f ? NextNoiseSigned() * (1f - u * 4f) * 0.4f : 0f;
                    return (thud * 0.65f + click) * 0.55f;
                }
                case SfxKind.BuildError:
                {
                    float gate = (u < 0.42f || u > 0.56f) ? 1f : 0f;
                    v.Phase = WrapPhase(v.Phase + TwoPi * 175f * dt);
                    return Saw(v.Phase) * gate * env * 0.32f;
                }
                case SfxKind.BuildComplete:
                {
                    float freq = u < 0.33f ? 523.25f : (u < 0.66f ? 659.25f : 783.99f);
                    v.Phase = WrapPhase(v.Phase + TwoPi * freq * dt);
                    v.Phase2 = WrapPhase(v.Phase2 + TwoPi * (freq * 2f) * dt);
                    return ((float)Math.Sin(v.Phase) * 0.72f + (float)Math.Sin(v.Phase2) * 0.28f) * env * 0.48f;
                }
                case SfxKind.Stimpack:
                {
                    // 주사기 치이익~ + 고주파 아드레날린 상승음
                    float n = NextNoiseSigned();
                    v.LpState += (n - v.LpState) * 0.38f;
                    float hiss = (n - v.LpState) * (float)Math.Sin(u * Math.PI) * 0.55f;
                    float freq = (420f + 980f * u) * pm;
                    v.Phase = WrapPhase(v.Phase + TwoPi * freq * dt);
                    return (hiss + (float)Math.Sin(v.Phase) * env * 0.30f) * 0.52f;
                }
                case SfxKind.SiegeMorph:
                {
                    // 유압 기어 회전 + 마지막 철컥 락킹음
                    float freq = (110f + 160f * (float)Math.Sin(u * Math.PI)) * pm;
                    v.Phase = WrapPhase(v.Phase + TwoPi * freq * dt);
                    float servo = Saw(v.Phase) * 0.25f * (1f - Math.Abs(u - 0.5f));
                    float clunk = u > 0.78f ? NextNoiseSigned() * (1f - (u - 0.78f) / 0.22f) * 0.55f : 0f;
                    return (servo + clunk) * 0.60f;
                }
                case SfxKind.Gunfire:
                {
                    // 가우스 소총: 타격감 있는 2연타 펄스 + 하이패스 노이즈
                    float burst = (u < 0.42f ? (1f - u / 0.42f) : (u > 0.50f ? (1f - (u - 0.50f) / 0.50f) * 0.75f : 0f));
                    float n = NextNoiseSigned();
                    v.LpState += (n - v.LpState) * 0.45f;
                    v.Phase = WrapPhase(v.Phase + TwoPi * (260f - 150f * u) * pm * dt);
                    return (v.LpState * 0.65f + (float)Math.Sin(v.Phase) * 0.45f) * burst * 0.46f;
                }
                case SfxKind.Laser:
                {
                    // 프로토스 플라즈마/드라군/레이스 광선 (하강 주파수 스윕)
                    float freq = (1180f * (float)Math.Pow(0.24, u)) * pm;
                    v.Phase = WrapPhase(v.Phase + TwoPi * freq * dt);
                    return (Tri(v.Phase) * 0.65f + Saw(v.Phase) * 0.35f) * env * 0.36f;
                }
                case SfxKind.Flame:
                {
                    // 파이어뱃 화염방사: 밴드패스 로어링 노이즈
                    float n = NextNoiseSigned();
                    v.LpState += (n - v.LpState) * (0.12f + 0.16f * (1f - u));
                    v.BpState += (v.LpState - v.BpState) * 0.04f;
                    float shape = (float)Math.Sin(u * Math.PI);
                    return (v.LpState - v.BpState) * shape * 0.95f;
                }
                case SfxKind.Explosion:
                {
                    // 시즈탱크/리버/마인 폭발: 묵직한 서브 피치 드롭 + 로우패스 폭음
                    float freq = (135f * (float)Math.Pow(0.22, u)) * pm;
                    v.Phase = WrapPhase(v.Phase + TwoPi * freq * dt);
                    float boom = (float)Math.Sin(v.Phase) * (float)Math.Pow(env, 1.5);
                    float n = NextNoiseSigned();
                    v.LpState += (n - v.LpState) * (0.28f * env + 0.05f);
                    return (boom * 0.70f + v.LpState * env * 0.75f) * 0.78f;
                }
                case SfxKind.Spine:
                {
                    // 러커 가시 분출: 땅 찢는 톱니 스윕 + 파열음
                    float freq = (320f - 210f * u) * pm;
                    v.Phase = WrapPhase(v.Phase + TwoPi * freq * dt);
                    float n = NextNoiseSigned();
                    v.LpState += (n - v.LpState) * 0.25f;
                    return (Saw(v.Phase) * 0.40f + v.LpState * 0.75f) * env * 0.56f;
                }
                case SfxKind.Storm:
                {
                    // 사이오닉 스톰 / 플레이그 / 야마토: 지직거리는 FM 전기 방전
                    float carrier = (520f + 340f * (float)Math.Sin(t * 28f)) * pm;
                    float mod = (115f + 95f * u) * pm;
                    v.Phase = WrapPhase(v.Phase + TwoPi * carrier * dt);
                    v.Phase2 = WrapPhase(v.Phase2 + TwoPi * mod * dt);
                    float crackle = NextNoiseSigned() * (NextNoise01() > 0.78f ? 0.65f : 0.12f);
                    float arc = (float)Math.Sin(v.Phase + 3.2f * (float)Math.Sin(v.Phase2));
                    float shape = Math.Min(1f, u * 8f) * env;
                    return (arc * 0.55f + crackle * 0.55f) * shape * 0.52f;
                }
                case SfxKind.Heal:
                {
                    // 메딕 치료 빔: 부드럽게 상승하는 화음 쉬머
                    float f1 = (580f + 260f * u) * pm;
                    float f2 = f1 * 1.5f;
                    v.Phase = WrapPhase(v.Phase + TwoPi * f1 * dt);
                    v.Phase2 = WrapPhase(v.Phase2 + TwoPi * f2 * dt);
                    float shape = (float)Math.Sin(u * Math.PI);
                    return ((float)Math.Sin(v.Phase) * 0.65f + (float)Math.Sin(v.Phase2) * 0.35f) * shape * 0.30f;
                }
                case SfxKind.UnitDeath:
                {
                    float freq = (240f * (float)Math.Pow(0.28, u)) * pm;
                    v.Phase = WrapPhase(v.Phase + TwoPi * freq * dt);
                    float n = NextNoiseSigned();
                    v.LpState += (n - v.LpState) * 0.22f;
                    return ((float)Math.Sin(v.Phase) * 0.45f + v.LpState * 0.55f) * env * env * 0.45f;
                }
                case SfxKind.BuildingExplosion:
                {
                    float freq = (115f * (float)Math.Pow(0.18, u)) * pm;
                    v.Phase = WrapPhase(v.Phase + TwoPi * freq * dt);
                    float boom = (float)Math.Sin(v.Phase) * env;
                    float n = NextNoiseSigned();
                    v.LpState += (n - v.LpState) * (0.30f * env + 0.04f);
                    float pulse2 = u > 0.28f && u < 0.55f ? 1.35f : 1.0f;
                    return (boom * 0.72f + v.LpState * env * 0.85f) * pulse2 * 0.82f;
                }
                case SfxKind.Victory:
                {
                    float freq = u < 0.22f ? 523.25f : (u < 0.44f ? 659.25f : (u < 0.66f ? 783.99f : 1046.5f));
                    v.Phase = WrapPhase(v.Phase + TwoPi * freq * dt);
                    v.Phase2 = WrapPhase(v.Phase2 + TwoPi * (freq * 0.5f) * dt);
                    return (Tri(v.Phase) * 0.65f + (float)Math.Sin(v.Phase2) * 0.35f) * env * 0.55f;
                }
                case SfxKind.Defeat:
                {
                    float freq = u < 0.33f ? 392.0f : (u < 0.66f ? 349.23f : 293.66f);
                    v.Phase = WrapPhase(v.Phase + TwoPi * freq * dt);
                    return (Saw(v.Phase) * 0.35f + (float)Math.Sin(v.Phase) * 0.65f) * env * 0.45f;
                }
                default:
                    return 0f;
            }
        }

        private static float WrapPhase(float p)
        {
            if (p >= TwoPi) p -= TwoPi * (int)(p / TwoPi);
            return p;
        }

        private static float Saw(float p) => (p / (float)Math.PI) - 1f;

        private static float Tri(float p)
        {
            float x = p / (float)Math.PI; // 0..2
            return x < 1f ? (2f * x - 1f) : (3f - 2f * x);
        }

        private static float SoftClip(float x) => x / (1f + Math.Abs(x));

        private float NextNoise01()
        {
            uint x = _noiseSeed;
            x ^= x << 13;
            x ^= x >> 17;
            x ^= x << 5;
            _noiseSeed = x;
            return (x & 0xFFFF) * (1f / 65535f);
        }

        private float NextNoiseSigned() => NextNoise01() * 2f - 1f;

        #endregion

        #region IDisposable & WinMM P/Invoke

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            CleanupWaveOut();
        }

        private void CleanupWaveOut()
        {
            _stop = true;
            try { _waveEvent?.Set(); } catch { }
            try { _audioThread?.Join(500); } catch { }
            _audioThread = null;

            if (_hWaveOut != IntPtr.Zero)
            {
                try { waveOutReset(_hWaveOut); } catch { }
                if (_hdrHandles != null)
                {
                    for (int i = 0; i < _hdrHandles.Length; i++)
                    {
                        if (_hdrHandles[i].IsAllocated)
                        {
                            try { waveOutUnprepareHeader(_hWaveOut, _hdrHandles[i].AddrOfPinnedObject(), (uint)Marshal.SizeOf<WAVEHDR>()); } catch { }
                            _hdrHandles[i].Free();
                        }
                    }
                }
                try { waveOutClose(_hWaveOut); } catch { }
                _hWaveOut = IntPtr.Zero;
            }

            if (_pcmHandles != null)
            {
                for (int i = 0; i < _pcmHandles.Length; i++)
                    if (_pcmHandles[i].IsAllocated) _pcmHandles[i].Free();
            }

            try { _waveEvent?.Dispose(); } catch { }
            _waveEvent = null;
        }

        private const uint CALLBACK_EVENT = 0x00050000;
        private const uint WHDR_DONE = 0x00000001;
        private static readonly int OffsetFlags = (int)Marshal.OffsetOf<WAVEHDR>(nameof(WAVEHDR.dwFlags));

        [StructLayout(LayoutKind.Sequential)]
        private struct WAVEFORMATEX
        {
            public ushort wFormatTag;
            public ushort nChannels;
            public uint nSamplesPerSec;
            public uint nAvgBytesPerSec;
            public ushort nBlockAlign;
            public ushort wBitsPerSample;
            public ushort cbSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WAVEHDR
        {
            public IntPtr lpData;
            public uint dwBufferLength;
            public uint dwBytesRecorded;
            public IntPtr dwUser;
            public uint dwFlags;
            public uint dwLoops;
            public IntPtr lpNext;
            public IntPtr reserved;
        }

        [DllImport("winmm.dll")]
        private static extern int waveOutOpen(out IntPtr hWaveOut, uint uDeviceID, ref WAVEFORMATEX lpFormat, IntPtr dwCallback, IntPtr dwInstance, uint fdwOpen);

        [DllImport("winmm.dll")]
        private static extern int waveOutPrepareHeader(IntPtr hWaveOut, IntPtr lpWaveOutHdr, uint uSize);

        [DllImport("winmm.dll")]
        private static extern int waveOutUnprepareHeader(IntPtr hWaveOut, IntPtr lpWaveOutHdr, uint uSize);

        [DllImport("winmm.dll")]
        private static extern int waveOutWrite(IntPtr hWaveOut, IntPtr lpWaveOutHdr, uint uSize);

        [DllImport("winmm.dll")]
        private static extern int waveOutReset(IntPtr hWaveOut);

        [DllImport("winmm.dll")]
        private static extern int waveOutClose(IntPtr hWaveOut);

        #endregion
    }
}
