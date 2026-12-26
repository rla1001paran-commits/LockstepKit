using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using LockstepKit.Core.Serialization;
using LockstepKit.Protocol.Messages;
using LockstepKit.Simulation.Deterministic;

namespace LockstepKit.Replay
{
    /// <summary>
    /// 리플레이 녹화 코어 (Pure C# — UnityEngine 의존 없음).
    ///
    /// 하는 일은 딱 하나: <b>이미 바이트로 직렬화된 커맨드를 틱별로 모아 둔다.</b>
    /// 커맨드를 해석하지도, 시뮬레이션을 건드리지도 않는다 → 녹화가 결정론에 영향을 줄 수 없다.
    ///
    /// 스트림이 2개인 이유는 <see cref="ReplayData.AIInputs"/> 주석 참조
    /// (사람 = 틱 1단계 / AI = 틱 1.5단계. 적용 단계가 다르므로 합칠 수 없다).
    ///
    /// 호출 계약:
    ///   · <see cref="StartRecording"/> 는 게임 시작 시 1회
    ///   · <see cref="RecordHumanTick"/> 은 틱당 최대 1회 (LockstepManagerCore.OnTickInputsReady)
    ///   · <see cref="RecordAICommand"/> 는 틱당 AI 수만큼 (Phase 1.5, playerId 오름차순)
    ///   · 틱 번호는 <b>단조 증가</b>한다 (ExecuteTick 이 ++ 만 한다)
    /// </summary>
    public class ReplayRecorderCore
    {
        #region 상태

        private bool _isRecording;

        // 헤더 재료 (StartRecording 에서 확정)
        private GameStartMessage _start;
        private string _stageId;
        private string _buildId;
        private string _dataFingerprint;
        private string _simCodeHash;
        private byte[] _dataSnapshot;
        private int _dataSnapshotFormat;
        private long _recordedAtUnixSec;
        private int[] _inputDriverPlayerIds;

        // 참가자 이름 (표시 전용). 이름 해석은 Unity 쪽 어댑터가 하고 코어는 그대로 보관만 한다
        //   — 코어는 Pure C# 이라 세션/유저설정을 볼 수 없다.
        private int[] _namePlayerIds;
        private string[] _playerNames;

        // 녹화 PC 의 제보 코드 (표시 전용). 이름과 같은 이유로 어댑터가 넘겨준다.
        private string _recorderCode;

        // 참가자별 제보 코드 (표시 전용). _namePlayerIds 와 병렬.
        private string[] _playerCodes;

        // 스트림
        private readonly List<ReplayTickData> _humanTicks = new List<ReplayTickData>();
        private readonly List<ReplayTickData> _aiTicks = new List<ReplayTickData>();
        private readonly List<ReplayHashCheckpoint> _hashes = new List<ReplayHashCheckpoint>();

        // AI 스트림 조립용 — 한 틱에 AI 여러 명이 각각 Flush 하므로 틱이 바뀔 때 확정한다.
        private int _aiPendingTick = -1;
        private readonly List<ReplayPlayerInput> _aiPendingInputs = new List<ReplayPlayerInput>();

        // 사람 스트림 조립용 재사용 버퍼 (playerId 정렬용). 매 틱 new 금지.
        private readonly List<int> _sortedPlayerIdsCache = new List<int>(8);

        // 해시 기록 간격 판정용 (마지막으로 기록한 틱). -1 = 아직 없음.
        private int _lastHashTick = -1;

        private int _finalTick;
        private bool _invalidated;
        private string _invalidatedReason;

        #endregion

        #region 조회

        public bool IsRecording => _isRecording;

        /// <summary>커맨드가 실제로 담긴 사람 틱 수 (빈 틱은 저장하지 않으므로 총 틱 수와 다르다).</summary>
        public int HumanTickCount => _humanTicks.Count;

        /// <summary>커맨드가 담긴 AI 틱 수. AI 대전 녹화 검증 시 <b>0이면 실패</b>다.</summary>
        public int AITickCount => _aiTicks.Count;

        public int HashCount => _hashes.Count;

        public bool Invalidated => _invalidated;

        #endregion

        #region 시작 / 종료

        /// <summary>
        /// 녹화 당시 게임 데이터 SO 스냅샷을 싣는다 (<see cref="StartRecording"/> 직후). null 이면 동봉 없이 녹화된다.
        /// </summary>
        public void SetDataSnapshot(byte[] snapshot, int format)
        {
            _dataSnapshot = snapshot;
            _dataSnapshotFormat = format;
        }

        /// <summary>
        /// 녹화 시작. 이전 판의 잔존 상태를 모두 버린다.
        /// </summary>
        /// <param name="msg">게임 시작 메시지 — 그대로 헤더가 된다 (시드·템포·명부 전부 포함)</param>
        /// <param name="stageId">스테이지 식별자 (재생 시 로드할 맵)</param>
        /// <param name="buildId"><see cref="ReplayFingerprint.GetBuildId"/></param>
        /// <param name="dataFingerprint"><see cref="ReplayFingerprint.ComputeDataFingerprint"/></param>
        /// <param name="recordedAtUnixSec">녹화 시각. Pure C# 유지를 위해 외부에서 주입받는다</param>
        /// <param name="inputDriverPlayerIds">
        /// StartLockstep 에 넘긴 입력 드라이버 목록. <b>재생 필수</b> —
        /// <see cref="ReplayData.InputDriverPlayerIds"/> 주석 참조. 복사해서 보관한다.
        /// </param>
        /// <param name="namePlayerIds">참가자 이름의 playerId. <b>표시 전용</b> — 없어도 녹화는 정상이다.</param>
        /// <param name="playerNames"><paramref name="namePlayerIds"/> 와 같은 순서의 표시용 이름.</param>
        public void StartRecording(GameStartMessage msg, string stageId,
                                   string buildId, string dataFingerprint, long recordedAtUnixSec,
                                   List<int> inputDriverPlayerIds,
                                   int[] namePlayerIds = null, string[] playerNames = null,
                                   string recorderCode = null, string[] playerCodes = null,
                                   string simCodeHash = null)
        {
            Reset();

            _start = msg;
            _stageId = stageId ?? string.Empty;
            _buildId = buildId ?? string.Empty;
            _dataFingerprint = dataFingerprint ?? string.Empty;
            _simCodeHash = simCodeHash ?? string.Empty;
            _recordedAtUnixSec = recordedAtUnixSec;

            // 호출부 리스트를 그대로 들고 있지 않는다 — 게임 진행 중 변할 수 있다
            // (플레이어 이탈 시 LockstepManagerCore.RemovePlayer 가 목록을 줄인다).
            // 녹화가 필요한 것은 **시작 시점의 확정 집합**이다.
            _inputDriverPlayerIds = inputDriverPlayerIds != null
                ? inputDriverPlayerIds.ToArray()
                : Array.Empty<int>();

            // 길이가 어긋난 쌍은 아예 버린다 — 반쪽만 남으면 "P3 의 이름" 이 P1 에 붙어
            //   목록 필터가 조용히 틀린 결과를 낸다(없는 것보다 나쁘다).
            bool namesOk = namePlayerIds != null && playerNames != null
                           && namePlayerIds.Length == playerNames.Length
                           && namePlayerIds.Length > 0;
            _namePlayerIds = namesOk ? namePlayerIds : null;
            _playerNames = namesOk ? playerNames : null;
            _recorderCode = string.IsNullOrEmpty(recorderCode) ? null : recorderCode;
            // 이름과 같은 규칙 — 길이가 어긋나면 남의 코드가 붙으므로 통째로 버린다.
            _playerCodes = namesOk && playerCodes != null && playerCodes.Length == namePlayerIds.Length
                ? playerCodes : null;

            // 30분분을 미리 잡아 재할당을 없앤다. 사람 스트림은 대부분 빈 틱이라 훨씬 적게 쓰지만,
            // AI 대전은 판단 주기마다 채워지므로 넉넉한 쪽이 맞다.
            // TICK_RATE 는 float(20f) 이므로 캐스팅 필요.
            int presize = (int)(ReplayConst.PRESIZE_MINUTES * 60 * SimulationConst.TickRate);
            if (_humanTicks.Capacity < presize) _humanTicks.Capacity = presize;
            if (_hashes.Capacity < presize / ReplayConst.HASH_CHECKPOINT_INTERVAL)
                _hashes.Capacity = presize / ReplayConst.HASH_CHECKPOINT_INTERVAL;

            _isRecording = true;
        }

        /// <summary>
        /// [이어가기 · H3-SAVE] 앞 판의 녹화를 <paramref name="uptoTick"/> 까지 그대로 싣고 이어서 녹화한다.
        /// 결과 리플레이 = 처음부터 이어 한 끝까지 한 판 (다음 이어가기·재생이 그대로 쓴다).
        /// 머리(시작 정보·데이터 동봉·참가자)는 앞 판 것, 빌드·지문·녹화 시각은 지금 것.
        /// </summary>
        public void ContinueFrom(ReplayData d, int uptoTick, string buildId, string dataFingerprint,
                                 long recordedAtUnixSec, string simCodeHash)
        {
            StartRecording(d.Start, d.StageId, buildId, dataFingerprint, recordedAtUnixSec,
                           d.InputDriverPlayerIds != null ? new List<int>(d.InputDriverPlayerIds) : new List<int>(),
                           d.NamePlayerIds, d.PlayerNames, d.RecorderCode, d.PlayerCodes, simCodeHash);
            _dataSnapshot = d.DataSnapshot;
            _dataSnapshotFormat = d.DataSnapshotFormat;
            if (d.HumanInputs != null)
                for (int i = 0; i < d.HumanInputs.Length; i++) if (d.HumanInputs[i].Tick <= uptoTick) _humanTicks.Add(d.HumanInputs[i]);
            if (d.AIInputs != null)
                for (int i = 0; i < d.AIInputs.Length; i++) if (d.AIInputs[i].Tick <= uptoTick) _aiTicks.Add(d.AIInputs[i]);
            if (d.Hashes != null)
                for (int i = 0; i < d.Hashes.Length; i++)
                    if (d.Hashes[i].Tick <= uptoTick) { _hashes.Add(d.Hashes[i]); _lastHashTick = d.Hashes[i].Tick; }
        }

        /// <summary>
        /// 녹화 종료. 조립 중이던 AI 틱을 확정한 뒤 최종 틱을 기록한다.
        /// </summary>
        public void StopRecording(int finalTick)
        {
            if (!_isRecording) return;

            FlushPendingAITick();
            _finalTick = finalTick;
            _isRecording = false;
        }

        /// <summary>
        /// 커맨드 스트림 밖에서 시뮬 상태가 바뀌었음을 표시한다 → 이 파일은 재생 거부된다.
        ///
        /// 현재 유일한 호출자는 치트다. <c>CheatManager</c> 가 커맨드가 아니라
        /// <c>ResourceManager.AddResources()</c> 를 직접 호출하므로 스트림에 흔적이 남지 않는다.
        /// 첫 사유만 보존한다 (최초 원인이 가장 중요하다).
        /// </summary>
        public void Invalidate(string reason)
        {
            if (_invalidated) return;
            _invalidated = true;
            _invalidatedReason = string.IsNullOrEmpty(reason) ? "unknown" : reason;
        }

        /// <summary>전체 상태 초기화 (재시작 대비).</summary>
        public void Reset()
        {
            _isRecording = false;
            _humanTicks.Clear();
            _aiTicks.Clear();
            _hashes.Clear();
            _aiPendingTick = -1;
            _aiPendingInputs.Clear();
            _lastHashTick = -1;
            _sortedPlayerIdsCache.Clear();
            _finalTick = 0;
            _invalidated = false;
            _invalidatedReason = null;
            _start = default;
            _stageId = null;
            _buildId = null;
            _dataFingerprint = null;
            _simCodeHash = null;
            _dataSnapshot = null;
            _dataSnapshotFormat = 0;
            _recordedAtUnixSec = 0;
            _inputDriverPlayerIds = null;
            _namePlayerIds = null;
            _playerNames = null;
            _recorderCode = null;
            _playerCodes = null;
        }

        #endregion

        #region 녹화 — 사람 입력

        /// <summary>
        /// 한 틱의 사람(네트워크) 입력을 기록한다.
        /// 호출 지점: <c>LockstepManagerCore.OnTickInputsReady</c> — <c>ClearUpToTick()</c> 보다 앞이라 유실 없음.
        ///
        /// <b>전원이 빈 입력이면 아무것도 저장하지 않는다.</b> 실제 게임에서는 매 틱 전원이 입력을
        /// 제출하므로(빈 배열이라도) 이 스킵이 파일 크기의 대부분을 결정한다.
        /// ⚠️ 그 대가로 재생 측은 <b>빈 틱을 합성</b>해야 한다 (HasAllInputsForTick 게이트).
        /// </summary>
        public void RecordHumanTick(int tick, Dictionary<int, byte[]> inputs)
        {
            if (!_isRecording || inputs == null || inputs.Count == 0) return;

            // 1) 실제 커맨드가 있는지 먼저 확인 — 없으면 할당 0 으로 빠져나간다 (핫패스).
            bool hasAny = false;
            foreach (var kvp in inputs)
            {
                if (kvp.Value != null && kvp.Value.Length > 0) { hasAny = true; break; }
            }
            if (!hasAny) return;

            // 2) playerId 오름차순 — 재생 시 적용 순서를 녹화와 동일하게 만들기 위함.
            _sortedPlayerIdsCache.Clear();
            foreach (var kvp in inputs)
            {
                if (kvp.Value != null && kvp.Value.Length > 0)
                    _sortedPlayerIdsCache.Add(kvp.Key);
            }
            _sortedPlayerIdsCache.Sort();

            var arr = new ReplayPlayerInput[_sortedPlayerIdsCache.Count];
            for (int i = 0; i < _sortedPlayerIdsCache.Count; i++)
            {
                int pid = _sortedPlayerIdsCache[i];
                arr[i] = new ReplayPlayerInput
                {
                    PlayerId = pid,
                    CommandData = CopyBytes(inputs[pid])
                };
            }

            _humanTicks.Add(new ReplayTickData { Tick = tick, Inputs = arr });
        }

        #endregion

        #region 녹화 — AI 입력

        /// <summary>
        /// AI 한 명의 한 틱 커맨드를 기록한다 (Phase 1.5).
        /// 호출 지점: <c>LockstepRunner.ProcessAITick</c> 이 AI 에게 넘기는 executor 래퍼.
        ///
        /// 같은 틱에 AI 가 여러 명이면 여러 번 호출된다 → <b>호출 순서를 그대로 보존</b>한다.
        /// (AIPlayerManager 가 playerId 오름차순으로 순회하므로 그 순서가 곧 결정론 순서다.
        ///  여기서 다시 정렬하지 않는 이유: 정렬 기준을 이중으로 두면 한쪽이 바뀔 때 조용히 어긋난다.)
        /// </summary>
        public void RecordAICommand(int tick, int playerId, byte[] data)
        {
            if (!_isRecording) return;
            if (data == null || data.Length == 0) return;   // 빈 발행은 시뮬에 영향 0

            // 틱이 넘어갔으면 이전 틱을 확정한다. (틱 번호는 단조 증가한다)
            if (_aiPendingTick != tick)
            {
                FlushPendingAITick();
                _aiPendingTick = tick;
            }

            _aiPendingInputs.Add(new ReplayPlayerInput
            {
                PlayerId = playerId,
                CommandData = CopyBytes(data)
            });
        }

        /// <summary>조립 중이던 AI 틱을 스트림에 확정한다.</summary>
        private void FlushPendingAITick()
        {
            if (_aiPendingTick < 0 || _aiPendingInputs.Count == 0)
            {
                _aiPendingInputs.Clear();
                return;
            }

            _aiTicks.Add(new ReplayTickData
            {
                Tick = _aiPendingTick,
                Inputs = _aiPendingInputs.ToArray()
            });
            _aiPendingInputs.Clear();
        }

        #endregion

        #region 녹화 — 검증 해시

        /// <summary>
        /// 이 틱에 해시를 기록할 것인가 (간격 판정만). 호출부가 <b>프로브 산출을 아끼기 위해</b> 먼저 묻는다.
        /// 간격 규칙의 권위는 여기 하나다 — 판정이 두 곳으로 갈리면 조용히 어긋난다.
        /// </summary>
        public bool WillRecordHash(int tick)
        {
            if (!_isRecording) return false;
            return _lastHashTick < 0 || tick - _lastHashTick >= ReplayConst.HASH_CHECKPOINT_INTERVAL;
        }

        /// <summary>
        /// 상태 해시 체크포인트를 기록한다.
        /// 호출 지점: <c>DesyncDetector.HandleTickProcessed</c> (이미 매 틱 계산하고 있다).
        /// 간격 필터는 호출부가 아니라 여기서 한다 — 기록 밀도의 권위를 한 곳에 두기 위함.
        /// </summary>
        public void RecordHash(int tick, uint hash, ReplayProbe probe)
        {
            if (!_isRecording) return;

            // 간격 판정을 "나머지 0" 이 아니라 "직전 기록에서 INTERVAL 틱 이상 경과" 로 한다.
            //   왜 — 호출부(DesyncDetector) 의 _checkInterval 은 씬 설정값이다. 그게 25 같은 값이면
            //   20의 배수 틱이 아예 안 들어와 체크포인트가 0개가 된다. 경과 기준이면 어떤 값이든 동작한다.
            if (_lastHashTick >= 0 && tick - _lastHashTick < ReplayConst.HASH_CHECKPOINT_INTERVAL)
                return;

            _lastHashTick = tick;
            _hashes.Add(new ReplayHashCheckpoint
            {
                Tick = tick,
                StateHash = hash,
                // 항목별 진단 스칼라 — 합산 해시만으로는 "무엇이" 갈렸는지 알 수 없다.
                //   녹화·재생이 같은 빌더를 써야 비교가 의미를 갖는다.
                Probe = probe
            });
        }

        #endregion

        #region 직렬화

        /// <summary>
        /// 녹화 결과를 <see cref="ReplayData"/> 로 조립한다.
        /// <see cref="StopRecording"/> 이후에 호출할 것 (조립 중인 AI 틱이 확정되어야 한다).
        /// </summary>
        public ReplayData BuildData()
        {
            return new ReplayData
            {
                FormatVersion = ReplayConst.FORMAT_VERSION,
                ReplayVersion = ReplayConst.REPLAY_VERSION,
                BuildId = _buildId,
                SimCodeHash = _simCodeHash,
                DataFingerprint = _dataFingerprint,
                StageId = _stageId,
                RecordedAtUnixSec = _recordedAtUnixSec,

                Start = _start,
                InputDriverPlayerIds = _inputDriverPlayerIds,

                // 표시 전용 — 재생 경로는 읽지 않는다 (ReplayData.PlayerNames 주석 참조)
                NamePlayerIds = _namePlayerIds,
                PlayerNames = _playerNames,
                RecorderCode = _recorderCode,
                PlayerCodes = _playerCodes,

                HumanInputs = _humanTicks.ToArray(),
                AIInputs = _aiTicks.ToArray(),

                FinalTick = _finalTick,
                Hashes = _hashes.ToArray(),
                Invalidated = _invalidated,
                InvalidatedReason = _invalidatedReason,

                // 후속 기능 자리 — 지금은 채우지 않는다 (ReplayData 주석 참조)
                TraceFileName = null,

                DataSnapshot = _dataSnapshot,
                DataSnapshotFormat = _dataSnapshot != null ? _dataSnapshotFormat : 0
            };
        }

        #endregion

        #region 유틸

        /// <summary>
        /// 바이트 복사. 원본은 네트워크/커맨드 계층 소유이므로 <b>참조를 들고 있지 않는다.</b>
        ///
        /// 지금 구현상 그 배열이 재사용되지는 않지만(MessagePackSerializer.Serialize 는 매번 새 배열),
        /// 녹화가 <b>다른 계층의 버퍼 수명에 의존하지 않게</b> 잘라둔다.
        /// 빈 틱은 이미 걸러졌으므로 이 복사는 실제 커맨드가 있는 드문 틱에서만 일어난다.
        /// </summary>
        private static byte[] CopyBytes(byte[] src)
        {
            if (src == null || src.Length == 0) return Array.Empty<byte>();
            var dst = new byte[src.Length];
            Buffer.BlockCopy(src, 0, dst, 0, src.Length);
            return dst;
        }

        #endregion
    }

    /// <summary>
    /// 리플레이 파일 직렬화 (외부 의존성 없는 2-블록 바이너리 + Deflate).
    /// 컨테이너 = ["LKRP"(4B)] [formatByte=1] [int32 headerLen] [headerBlock] [int32 bodyLen] [bodyBlock]
    /// 헤더와 본문(커맨드·해시 스트림)을 분리 압축하므로 <see cref="DeserializeHeader"/> 는 본문 압축을 풀지 않고 즉시 헤더만 읽습니다.
    /// </summary>
    public static class ReplaySerializer
    {
        private static readonly byte[] Magic = { (byte)'L', (byte)'K', (byte)'R', (byte)'P' };
        private const byte ContainerVersion = 1;

        public static byte[] Serialize(ReplayData data)
        {
            if (data == null) return Array.Empty<byte>();

            byte[] headerBlock = BinaryCodec.Pack(bw => WriteHeader(bw, data), CompressionLevel.Optimal, 512);
            byte[] bodyBlock = BinaryCodec.Pack(bw => WriteBody(bw, data), CompressionLevel.Optimal, 4096);

            int total = 4 + 1 + 4 + headerBlock.Length + 4 + bodyBlock.Length;
            var result = new byte[total];
            int pos = 0;
            Buffer.BlockCopy(Magic, 0, result, pos, 4); pos += 4;
            result[pos++] = ContainerVersion;
            WriteInt32LE(result, pos, headerBlock.Length); pos += 4;
            Buffer.BlockCopy(headerBlock, 0, result, pos, headerBlock.Length); pos += headerBlock.Length;
            WriteInt32LE(result, pos, bodyBlock.Length); pos += 4;
            Buffer.BlockCopy(bodyBlock, 0, result, pos, bodyBlock.Length);
            return result;
        }

        /// <summary>
        /// 헤더만 역직렬화 (본문 커맨드·해시 스트림은 압축 해제조차 생략). 목록 정렬·필터용 — 실패 시 null.
        /// <see cref="ReplayHeader"/> 주석 참조.
        /// </summary>
        public static ReplayHeader DeserializeHeader(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0) return null;

            try
            {
                int replayLen = ReplaySnapshotFile.ReplayLength(bytes);
                if (!TryReadBlockSpans(bytes, replayLen, out int hdrOff, out int hdrLen, out _, out _))
                    return null;
                return BinaryCodec.Unpack(bytes, hdrOff, hdrLen, ReadHeader);
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>역직렬화. 실패 시 null (호출부가 Corrupt 로 판정).</summary>
        public static ReplayData Deserialize(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0) return null;

            try
            {
                int replayLen = ReplaySnapshotFile.ReplayLength(bytes);
                if (!TryReadBlockSpans(bytes, replayLen, out int hdrOff, out int hdrLen, out int bodyOff, out int bodyLen))
                    return null;

                ReplayHeader h = BinaryCodec.Unpack(bytes, hdrOff, hdrLen, ReadHeader);
                var data = new ReplayData
                {
                    FormatVersion = h.FormatVersion,
                    BuildId = h.BuildId,
                    DataFingerprint = h.DataFingerprint,
                    StageId = h.StageId,
                    RecordedAtUnixSec = h.RecordedAtUnixSec,
                    Start = h.Start,
                    FinalTick = h.FinalTick,
                    Invalidated = h.Invalidated,
                    InvalidatedReason = h.InvalidatedReason,
                    InputDriverPlayerIds = h.InputDriverPlayerIds,
                    NamePlayerIds = h.NamePlayerIds,
                    PlayerNames = h.PlayerNames,
                    RecorderCode = h.RecorderCode,
                    PlayerCodes = h.PlayerCodes,
                    ReplayVersion = h.ReplayVersion,
                    SimCodeHash = h.SimCodeHash,
                    DataSnapshotFormat = h.DataSnapshotFormat,
                    GameEnded = h.GameEnded,
                };

                BinaryCodec.Unpack(bytes, bodyOff, bodyLen, br =>
                {
                    ReadBodyInto(br, data);
                    return true;
                });

                return data;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static bool TryReadBlockSpans(byte[] bytes, int replayLen, out int hdrOff, out int hdrLen, out int bodyOff, out int bodyLen)
        {
            hdrOff = hdrLen = bodyOff = bodyLen = 0;
            if (replayLen < 13 || replayLen > bytes.Length) return false;
            if (bytes[0] != Magic[0] || bytes[1] != Magic[1] || bytes[2] != Magic[2] || bytes[3] != Magic[3]) return false;
            if (bytes[4] != ContainerVersion) return false;

            hdrLen = ReadInt32LE(bytes, 5);
            hdrOff = 9;
            if (hdrLen <= 0 || hdrOff + hdrLen + 4 > replayLen) return false;

            bodyLen = ReadInt32LE(bytes, hdrOff + hdrLen);
            bodyOff = hdrOff + hdrLen + 4;
            if (bodyLen <= 0 || bodyOff + bodyLen > replayLen) return false;
            return true;
        }

        private static void WriteInt32LE(byte[] buf, int off, int val)
        {
            buf[off] = (byte)(val & 0xFF);
            buf[off + 1] = (byte)((val >> 8) & 0xFF);
            buf[off + 2] = (byte)((val >> 16) & 0xFF);
            buf[off + 3] = (byte)((val >> 24) & 0xFF);
        }

        private static int ReadInt32LE(byte[] buf, int off)
        {
            return buf[off]
                 | (buf[off + 1] << 8)
                 | (buf[off + 2] << 16)
                 | (buf[off + 3] << 24);
        }

        private static void WriteHeader(BinaryWriter bw, ReplayData d)
        {
            bw.Write(d.FormatVersion);
            BinaryCodec.WriteString(bw, d.BuildId);
            BinaryCodec.WriteString(bw, d.DataFingerprint);
            BinaryCodec.WriteString(bw, d.StageId);
            bw.Write(d.RecordedAtUnixSec);
            MessageSerializer.WriteGameStartMessage(bw, d.Start);
            bw.Write(d.FinalTick);
            bw.Write(d.Invalidated);
            BinaryCodec.WriteString(bw, d.InvalidatedReason);
            BinaryCodec.WriteIntArray(bw, d.InputDriverPlayerIds);
            BinaryCodec.WriteIntArray(bw, d.NamePlayerIds);
            BinaryCodec.WriteStringArray(bw, d.PlayerNames);
            BinaryCodec.WriteString(bw, d.RecorderCode);
            BinaryCodec.WriteStringArray(bw, d.PlayerCodes);
            bw.Write(d.ReplayVersion);
            BinaryCodec.WriteString(bw, d.SimCodeHash);
            bw.Write(d.DataSnapshotFormat);
            bw.Write(d.GameEnded);
        }

        private static ReplayHeader ReadHeader(BinaryReader br) => new ReplayHeader
        {
            FormatVersion = br.ReadInt32(),
            BuildId = BinaryCodec.ReadString(br),
            DataFingerprint = BinaryCodec.ReadString(br),
            StageId = BinaryCodec.ReadString(br),
            RecordedAtUnixSec = br.ReadInt64(),
            Start = MessageSerializer.ReadGameStartMessage(br),
            FinalTick = br.ReadInt32(),
            Invalidated = br.ReadBoolean(),
            InvalidatedReason = BinaryCodec.ReadString(br),
            InputDriverPlayerIds = BinaryCodec.ReadIntArray(br),
            NamePlayerIds = BinaryCodec.ReadIntArray(br),
            PlayerNames = BinaryCodec.ReadStringArray(br),
            RecorderCode = BinaryCodec.ReadString(br),
            PlayerCodes = BinaryCodec.ReadStringArray(br),
            ReplayVersion = br.ReadInt32(),
            SimCodeHash = BinaryCodec.ReadString(br),
            DataSnapshotFormat = br.ReadInt32(),
            GameEnded = br.ReadBoolean(),
        };

        private static void WriteBody(BinaryWriter bw, ReplayData d)
        {
            WriteTickDataArray(bw, d.HumanInputs);
            WriteTickDataArray(bw, d.AIInputs);
            WriteHashCheckpoints(bw, d.Hashes);
            BinaryCodec.WriteString(bw, d.TraceFileName);
            BinaryCodec.WriteBytes(bw, d.DataSnapshot);
        }

        private static void ReadBodyInto(BinaryReader br, ReplayData d)
        {
            d.HumanInputs = ReadTickDataArray(br);
            d.AIInputs = ReadTickDataArray(br);
            d.Hashes = ReadHashCheckpoints(br);
            d.TraceFileName = BinaryCodec.ReadString(br);
            d.DataSnapshot = BinaryCodec.ReadBytes(br);
        }

        private static void WriteTickDataArray(BinaryWriter bw, ReplayTickData[] arr)
        {
            if (arr == null) { bw.Write(-1); return; }
            bw.Write(arr.Length);
            for (int i = 0; i < arr.Length; i++)
            {
                var td = arr[i];
                if (td == null) { bw.Write(false); continue; }
                bw.Write(true);
                bw.Write(td.Tick);
                if (td.Inputs == null)
                {
                    bw.Write(-1);
                }
                else
                {
                    bw.Write(td.Inputs.Length);
                    for (int j = 0; j < td.Inputs.Length; j++)
                    {
                        var inp = td.Inputs[j];
                        if (inp == null) { bw.Write(false); continue; }
                        bw.Write(true);
                        bw.Write(inp.PlayerId);
                        BinaryCodec.WriteBytes(bw, inp.CommandData);
                    }
                }
            }
        }

        private static ReplayTickData[] ReadTickDataArray(BinaryReader br)
        {
            int len = BinaryCodec.ReadArrayLength(br, 1);
            if (len < 0) return null;
            if (len == 0) return Array.Empty<ReplayTickData>();
            var arr = new ReplayTickData[len];
            for (int i = 0; i < len; i++)
            {
                if (!br.ReadBoolean()) continue;
                int tick = br.ReadInt32();
                int inLen = BinaryCodec.ReadArrayLength(br, 1);
                ReplayPlayerInput[] inputs = null;
                if (inLen == 0)
                {
                    inputs = Array.Empty<ReplayPlayerInput>();
                }
                else if (inLen > 0)
                {
                    inputs = new ReplayPlayerInput[inLen];
                    for (int j = 0; j < inLen; j++)
                    {
                        if (!br.ReadBoolean()) continue;
                        inputs[j] = new ReplayPlayerInput
                        {
                            PlayerId = br.ReadInt32(),
                            CommandData = BinaryCodec.ReadBytes(br),
                        };
                    }
                }
                arr[i] = new ReplayTickData { Tick = tick, Inputs = inputs };
            }
            return arr;
        }

        private static void WriteHashCheckpoints(BinaryWriter bw, ReplayHashCheckpoint[] arr)
        {
            if (arr == null) { bw.Write(-1); return; }
            bw.Write(arr.Length);
            for (int i = 0; i < arr.Length; i++)
            {
                var cp = arr[i];
                if (cp == null) { bw.Write(false); continue; }
                bw.Write(true);
                bw.Write(cp.Tick);
                bw.Write(cp.StateHash);
                WriteProbe(bw, cp.Probe);
            }
        }

        private static ReplayHashCheckpoint[] ReadHashCheckpoints(BinaryReader br)
        {
            int len = BinaryCodec.ReadArrayLength(br, 1);
            if (len < 0) return null;
            if (len == 0) return Array.Empty<ReplayHashCheckpoint>();
            var arr = new ReplayHashCheckpoint[len];
            for (int i = 0; i < len; i++)
            {
                if (!br.ReadBoolean()) continue;
                arr[i] = new ReplayHashCheckpoint
                {
                    Tick = br.ReadInt32(),
                    StateHash = br.ReadUInt32(),
                    Probe = ReadProbe(br),
                };
            }
            return arr;
        }

        private static void WriteProbe(BinaryWriter bw, ReplayProbe p)
        {
            if (p == null) { bw.Write(false); return; }
            bw.Write(true);
            bw.Write(p.RandomState);
            bw.Write(p.HeroHash);
            bw.Write(p.EnvHash);
            bw.Write(p.UnitCount);
            bw.Write(p.BuildingCount);
            bw.Write(p.NodeCount);
            bw.Write(p.AliveUnitCount);
            bw.Write(p.UnitHpSum);
            bw.Write(p.UnitPosMMSum);
            bw.Write(p.BuildingHpSum);
            bw.Write(p.BuildingTaskTickSum);
            bw.Write(p.NodeAmountSum);
            BinaryCodec.WriteIntArray(bw, p.Food);
            BinaryCodec.WriteIntArray(bw, p.Wood);
            bw.Write(p.UnitCarrySum);
            bw.Write(p.UnitMoveStateSum);
            bw.Write(p.UnitTargetGridSum);
            bw.Write(p.UnitAttackTargetSum);
            bw.Write(p.UnitLastAttackTickSum);
            bw.Write(p.NodeWorkerCountSum);
            bw.Write(p.NodeDepletedCount);
            bw.Write(p.BuildingQueueSum);
            BinaryCodec.WriteIntArray(bw, p.UnitIds);
            BinaryCodec.WriteUIntArray(bw, p.UnitHashes);
            BinaryCodec.WriteIntArray(bw, p.BuildingIds);
            BinaryCodec.WriteUIntArray(bw, p.BuildingHashes);
            bw.Write(p.UnitLastSearchTickSum);
            WriteUnitDetails(bw, p.UnitDetails);
            bw.Write(p.NodeInaccessibleCount);
            bw.Write(p.NodeInaccessibleSum);
        }

        private static ReplayProbe ReadProbe(BinaryReader br)
        {
            if (!br.ReadBoolean()) return null;
            return new ReplayProbe
            {
                RandomState = br.ReadUInt32(),
                HeroHash = br.ReadInt32(),
                EnvHash = br.ReadUInt32(),
                UnitCount = br.ReadInt32(),
                BuildingCount = br.ReadInt32(),
                NodeCount = br.ReadInt32(),
                AliveUnitCount = br.ReadInt32(),
                UnitHpSum = br.ReadInt64(),
                UnitPosMMSum = br.ReadInt64(),
                BuildingHpSum = br.ReadInt64(),
                BuildingTaskTickSum = br.ReadInt64(),
                NodeAmountSum = br.ReadInt64(),
                Food = BinaryCodec.ReadIntArray(br),
                Wood = BinaryCodec.ReadIntArray(br),
                UnitCarrySum = br.ReadInt64(),
                UnitMoveStateSum = br.ReadInt64(),
                UnitTargetGridSum = br.ReadInt64(),
                UnitAttackTargetSum = br.ReadInt64(),
                UnitLastAttackTickSum = br.ReadInt64(),
                NodeWorkerCountSum = br.ReadInt64(),
                NodeDepletedCount = br.ReadInt32(),
                BuildingQueueSum = br.ReadInt64(),
                UnitIds = BinaryCodec.ReadIntArray(br),
                UnitHashes = BinaryCodec.ReadUIntArray(br),
                BuildingIds = BinaryCodec.ReadIntArray(br),
                BuildingHashes = BinaryCodec.ReadUIntArray(br),
                UnitLastSearchTickSum = br.ReadInt64(),
                UnitDetails = ReadUnitDetails(br),
                NodeInaccessibleCount = br.ReadInt32(),
                NodeInaccessibleSum = br.ReadInt64(),
            };
        }

        private static void WriteUnitDetails(BinaryWriter bw, ReplayUnitDetail[] arr)
        {
            if (arr == null) { bw.Write(-1); return; }
            bw.Write(arr.Length);
            for (int i = 0; i < arr.Length; i++)
            {
                var u = arr[i];
                if (u == null) { bw.Write(false); continue; }
                bw.Write(true);
                bw.Write(u.Id);
                bw.Write(u.GridX);
                bw.Write(u.GridY);
                bw.Write(u.Hp);
                bw.Write(u.Flags);
                bw.Write(u.MoveState);
                bw.Write(u.PathIndex);
                bw.Write(u.TargetGridX);
                bw.Write(u.TargetGridY);
                bw.Write(u.PosMMX);
                bw.Write(u.PosMMZ);
                bw.Write(u.AttackTargetId);
                bw.Write(u.LastAttackTick);
                bw.Write(u.LastSearchTick);
                bw.Write(u.GatherState);
                bw.Write(u.CarryFood);
                bw.Write(u.CarryWood);
                bw.Write(u.GatherNodeId);
                bw.Write(u.EncourageAtk);
                bw.Write(u.EncourageDef);
                bw.Write(u.SimGridX);
                bw.Write(u.SimGridY);
                bw.Write(u.OccupiedX);
                bw.Write(u.OccupiedY);
                bw.Write(u.WaitStartTick);
                bw.Write(u.WaitTileX);
                bw.Write(u.WaitTileY);
                bw.Write(u.GridSetCount);
                bw.Write(u.GridSetSource);
            }
        }

        private static ReplayUnitDetail[] ReadUnitDetails(BinaryReader br)
        {
            int len = BinaryCodec.ReadArrayLength(br, 1);
            if (len < 0) return null;
            if (len == 0) return Array.Empty<ReplayUnitDetail>();
            var arr = new ReplayUnitDetail[len];
            for (int i = 0; i < len; i++)
            {
                if (!br.ReadBoolean()) continue;
                arr[i] = new ReplayUnitDetail
                {
                    Id = br.ReadInt32(),
                    GridX = br.ReadInt32(),
                    GridY = br.ReadInt32(),
                    Hp = br.ReadInt32(),
                    Flags = br.ReadInt32(),
                    MoveState = br.ReadInt32(),
                    PathIndex = br.ReadInt32(),
                    TargetGridX = br.ReadInt32(),
                    TargetGridY = br.ReadInt32(),
                    PosMMX = br.ReadInt32(),
                    PosMMZ = br.ReadInt32(),
                    AttackTargetId = br.ReadInt32(),
                    LastAttackTick = br.ReadInt32(),
                    LastSearchTick = br.ReadInt32(),
                    GatherState = br.ReadInt32(),
                    CarryFood = br.ReadInt32(),
                    CarryWood = br.ReadInt32(),
                    GatherNodeId = br.ReadInt32(),
                    EncourageAtk = br.ReadInt32(),
                    EncourageDef = br.ReadInt32(),
                    SimGridX = br.ReadInt32(),
                    SimGridY = br.ReadInt32(),
                    OccupiedX = br.ReadInt32(),
                    OccupiedY = br.ReadInt32(),
                    WaitStartTick = br.ReadInt32(),
                    WaitTileX = br.ReadInt32(),
                    WaitTileY = br.ReadInt32(),
                    GridSetCount = br.ReadInt32(),
                    GridSetSource = br.ReadInt32(),
                };
            }
            return arr;
        }
    }
}
