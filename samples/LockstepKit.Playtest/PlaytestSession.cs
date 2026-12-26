using System;
using System.Collections.Generic;
using LiteNetLib;
using LockstepKit.Protocol;
using LockstepKit.Protocol.Messages;
using LockstepKit.Protocol.Server;
using LockstepKit.Protocol.Transport;
using LockstepKit.Replay;
using LockstepKit.Simulation;
using LockstepKit.Simulation.Commands;
using LockstepKit.Simulation.Deterministic;
using LockstepKit.Simulation.Network;

namespace LockstepKit.Playtest
{
    public enum SessionMode
    {
        Live,
        Replay,
    }

    /// <summary>
    /// 플레이테스트 세션 컨트롤러.
    /// 내부에서 실제 <see cref="ServerRoom"/>과 독립된 2개의 락스텝 클라이언트(P1, P2)를 동시에 구동해
    /// 매 틱 상태 해시를 실시간 비교(Desync 0 검증)하고, 언제든 녹화된 리플레이를 재생할 수 있습니다.
    /// </summary>
    public sealed class PlaytestSession : IDisposable
    {
        private InMemoryTransportHub _hub;
        private ITransport _serverTransport;
        private ServerRoom _room;
        private LockstepClientNode _client1;
        private LockstepClientNode _client2;

        // 리플레이 재생 상태
        private ReplayPlayerCore _replayPlayer;
        private SimulationWorld _replayWorld;
        private PlaytestRtsSystem _replaySystem;
        private CommandExecutorCore _replayExecutor;
        private int _replayTick;
        private float _replayAccum;
        private byte[] _lastReplayBytes;
        private readonly ReplaySeekIndexManager _seekIndex = new ReplaySeekIndexManager();
        private string _replayTempFilePath;
        private ReplayData _activeReplayData;

        // AI 상태 (Client1/Client2 각각 독립적으로 Lockstep 커맨드 발행)
        private int _p1AiLastDecisionTick = -1;
        private int _p1AiTrainIndex;
        private int _p1AiWaveCounter;
        private int _p2AiLastDecisionTick = -1;
        private int _p2AiTrainIndex;
        private int _p2AiWaveCounter;

        public SessionMode Mode { get; private set; } = SessionMode.Live;
        public int ViewedPlayerId { get; set; } = 1;
        public int ConfiguredPlayerCount { get; set; } = 8; // 기본 8인 헌터 FFA!
        public MapKind SelectedMap { get; set; } = MapKind.Hunters8P;
        public RaceKind[] ConfiguredRaces { get; } =
        {
            RaceKind.Terran, // 0 unused
            RaceKind.Terran, RaceKind.Protoss, RaceKind.Zerg, RaceKind.Terran,
            RaceKind.Protoss, RaceKind.Zerg, RaceKind.Terran, RaceKind.Protoss,
        };
        public int[] ConfiguredTeams { get; } = new int[PlaytestRtsSystem.MaxPlayers + 1];
        public RaceKind Player1Race
        {
            get => ConfiguredRaces[1];
            set => ConfiguredRaces[1] = value;
        }
        public bool P1AiEnabled { get; set; } = false;
        public bool P2AiEnabled { get; set; } = true;
        public bool AiEnabled { get => P2AiEnabled; set => P2AiEnabled = value; }
        public int SpeedMultiplier { get; set; } = 1;
        public bool IsPaused { get; set; }

        public int CurrentTick => Mode == SessionMode.Replay ? _replayTick : (_client1?.LastExecutedTick ?? 0);
        public int ReplayFinalTick => _replayPlayer?.FinalTick ?? 0;
        public uint P1Hash => _client1?.LastHash ?? 0;
        public uint P2Hash => _client2?.LastHash ?? 0;
        public uint ReplayHash => _replayWorld?.ComputeStateHash() ?? 0;
        public int VerifiedTicks { get; private set; }
        public int DesyncCount { get; private set; }
        public int ReplayHashMatches { get; private set; }
        public int ReplayHashMismatches { get; private set; }
        public uint MatchSeed => _client1?.StartMsg.RandomSeed ?? 0;
        public bool HasRecordedReplay => _lastReplayBytes != null || (_client1 != null && _client1.LastExecutedTick > 5);
        public SeekIndexState SeekIndexState => _seekIndex.State;
        public float SeekIndexProgress => _seekIndex.Progress;
        public bool IsSeekReady => _seekIndex.IsSeekReady;

        internal byte[] ExportCurrentReplayBytes()
        {
            if (Mode == SessionMode.Live && _client1 != null && _client1.LastExecutedTick > 0)
            {
                _client1.Recorder.StopRecording(_client1.LastExecutedTick);
                var data = _client1.Recorder.BuildData();
                _lastReplayBytes = ReplaySerializer.Serialize(data);
            }
            return _lastReplayBytes;
        }

        public PlaytestRtsSystem ActiveSystem
        {
            get
            {
                if (Mode == SessionMode.Replay) return _replaySystem;
                return ViewedPlayerId == 2 ? _client2?.Rts : _client1?.Rts;
            }
        }

        public float InterpolationFactor
        {
            get
            {
                if (Mode == SessionMode.Replay)
                    return Math.Min(1f, Math.Max(0f, _replayAccum * SimulationConst.TickRate));
                var node = ViewedPlayerId == 2 ? _client2 : _client1;
                return node?.InterpolationFactor ?? 1f;
            }
        }

        public PlaytestSession()
        {
            CommandSerializer.WarmupFormatters();
            StartNewLiveMatch();
        }

        /// <summary>캠페인 트리거·초기 배치처럼 양측 락스텝 클라이언트 시뮬레이션에 동일 적용해야 하는 액션을 실행합니다.</summary>
        public void ApplyToAllSystems(Action<PlaytestRtsSystem> action)
        {
            if (action == null) return;
            if (_client1?.Rts != null) action(_client1.Rts);
            if (_client2?.Rts != null) action(_client2.Rts);
        }

        public void StartNewLiveMatch()
        {
            StopInternal();
            Mode = SessionMode.Live;
            VerifiedTicks = 0;
            DesyncCount = 0;
            _p1AiLastDecisionTick = -1;
            _p1AiTrainIndex = 0;
            _p1AiWaveCounter = 0;
            _p2AiLastDecisionTick = -1;
            _p2AiTrainIndex = 0;
            _p2AiWaveCounter = 0;
            IsPaused = false;

            _hub = new InMemoryTransportHub();
            _serverTransport = _hub.CreateEndpoint();
            _room = new ServerRoom(_serverTransport, new ServerRoomConfig { GameVersion = BuildVersion.Dev });
            _serverTransport.StartServer(17777);

            _client1 = new LockstepClientNode("Player 1", _hub.CreateEndpoint(), recordReplay: true);
            _client2 = new LockstepClientNode("AI (Player 2)", _hub.CreateEndpoint(), recordReplay: false);

            _client1.Connect("127.0.0.1", 17777);
            _client2.Connect("127.0.0.1", 17777);

            // 핸드셰이크·로비 입장·준비·게임 시작까지 즉시 펌프 (인메모리라 몇 ms 내 완료)
            for (int i = 0; i < 60 && !(_client1.PlayerId > 0 && _client2.PlayerId > 0 && _client1.IsRoomMaster); i++)
                PumpNetworkOnly();

            _client2.SendReady(true);
            for (int i = 0; i < 60 && !_client1.IsPlayerReady(_client2.PlayerId); i++)
                PumpNetworkOnly();

            _client1.SendStartGameRequest(new[] { _client1.PlayerId, _client2.PlayerId }, ConfiguredPlayerCount, Player1Race, SelectedMap, ConfiguredRaces, ConfiguredTeams);
            for (int i = 0; i < 60 && !(_client1.GameStarted && _client2.GameStarted); i++)
                PumpNetworkOnly();
        }

        public bool StartReplayFromCurrentMatch()
        {
            if (Mode == SessionMode.Live && _client1 != null && _client1.LastExecutedTick > 0)
            {
                _client1.Recorder.StopRecording(_client1.LastExecutedTick);
                var data = _client1.Recorder.BuildData();
                _lastReplayBytes = ReplaySerializer.Serialize(data);
            }

            if (_lastReplayBytes == null || _lastReplayBytes.Length == 0)
                return false;

            var loaded = ReplaySerializer.Deserialize(_lastReplayBytes);
            var player = new ReplayPlayerCore();
            if (!player.Load(loaded)) return false;

            _replayPlayer = player;
            _activeReplayData = loaded;
            _replayWorld = new SimulationWorld();
            _replaySystem = new PlaytestRtsSystem(_replayWorld.Random);
            ApplyStartConfigToSystem(_replaySystem, loaded.Start);
            _replayWorld.RegisterSystem(_replaySystem);
            _replayWorld.Reset(loaded.Start.RandomSeed);

            _replayExecutor = new CommandExecutorCore();
            RegisterHandlers(_replayExecutor, _replaySystem);

            _replayTick = 0;
            _replayAccum = 0f;
            ReplayHashMatches = 0;
            ReplayHashMismatches = 0;
            Mode = SessionMode.Replay;
            IsPaused = false;

            // 공유용 경량 리플레이(꼬리 없음)로 즉시 재생을 시작한 뒤, 백그라운드에서 구간 이동 인덱스(.lksnap) 자동 생성
            StartBackgroundSeekIndexForBytes(_lastReplayBytes);
            return true;
        }

        /// <summary>리플레이 재생 중 목표 틱으로 즉시 구간 이동(Seek)합니다.</summary>
        public bool SeekReplayToTick(int targetTick, out string error)
        {
            error = null;
            if (Mode != SessionMode.Replay || _replayPlayer == null || _activeReplayData == null)
            {
                error = "리플레이 재생 중이 아닙니다.";
                return false;
            }

            int clamped = Math.Max(_replayPlayer.StartTick, Math.Min(_replayPlayer.FinalTick, targetTick));
            if (!_seekIndex.TryBuildSnapshotForTick(clamped, out byte[] snapBuf, out int snapLen, out int snapTick, out error))
                return false;

            var seekWorld = new SimulationWorld();
            var seekSys = new PlaytestRtsSystem(seekWorld.Random);
            ApplyStartConfigToSystem(seekSys, _activeReplayData.Start);
            seekWorld.RegisterSystem(seekSys);
            seekWorld.Reset(_activeReplayData.Start.RandomSeed);
            seekWorld.ReadSnapshot(new LockstepKit.Core.Snapshot.SnapshotReader(snapBuf, snapLen));

            var seekExec = new CommandExecutorCore();
            RegisterHandlers(seekExec, seekSys);

            var pids = new List<int>(8);
            int cur = snapTick + 1;
            while (cur <= clamped)
            {
                var inputs = _replayPlayer.GetHumanInputsForTick(cur);
                pids.Clear();
                foreach (int pid in inputs.Keys) pids.Add(pid);
                pids.Sort();
                for (int i = 0; i < pids.Count; i++)
                    seekExec.ExecuteCommands(cur, pids[i], inputs[pids[i]]);
                seekWorld.UpdateTick(cur);
                cur++;
            }

            _replayWorld = seekWorld;
            _replaySystem = seekSys;
            _replayExecutor = seekExec;
            _replayTick = cur;
            _replayAccum = 0f;
            return true;
        }

        /// <summary>현재 녹화된 리플레이를 스냅샷 꼬리 없는 공유용 경량 파일(.lkrep)로 저장합니다.</summary>
        public bool SaveShareableReplay(string dstPath, out long finalBytes)
        {
            finalBytes = 0;
            byte[] raw = ExportCurrentReplayBytes();
            if (raw == null || raw.Length == 0 || string.IsNullOrEmpty(dstPath)) return false;

            byte[] stripped = ReplaySnapshotFile.StripSnapshotBlock(raw);
            string dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(dstPath));
            if (!string.IsNullOrEmpty(dir)) System.IO.Directory.CreateDirectory(dir);
            System.IO.File.WriteAllBytes(dstPath, stripped);
            finalBytes = stripped.Length;
            return true;
        }

        private void StartBackgroundSeekIndexForBytes(byte[] replayBytes)
        {
            CleanupReplayTempFiles();
            if (replayBytes == null || replayBytes.Length == 0) return;

            try
            {
                string tmpDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "lockstepkit_playtest_seek");
                System.IO.Directory.CreateDirectory(tmpDir);
                _replayTempFilePath = System.IO.Path.Combine(tmpDir, "replay_" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".lkrep");
                System.IO.File.WriteAllBytes(_replayTempFilePath, replayBytes);

                SimulationWorld bgWorld = null;
                PlaytestRtsSystem bgSys = null;
                CommandExecutorCore bgExec = null;
                var bgPids = new List<int>(8);

                _seekIndex.AttachOrRebuildAsync(
                    _replayTempFilePath,
                    intervalTicks: 600,
                    initWorld: data =>
                    {
                        bgWorld = new SimulationWorld();
                        bgSys = new PlaytestRtsSystem(bgWorld.Random);
                        ApplyStartConfigToSystem(bgSys, data.Start);
                        bgWorld.RegisterSystem(bgSys);
                        bgWorld.Reset(data.Start.RandomSeed);
                        bgExec = new CommandExecutorCore();
                        RegisterHandlers(bgExec, bgSys);
                    },
                    stepTick: (t, player) =>
                    {
                        var inputs = player.GetHumanInputsForTick(t);
                        bgPids.Clear();
                        foreach (int pid in inputs.Keys) bgPids.Add(pid);
                        bgPids.Sort();
                        for (int i = 0; i < bgPids.Count; i++)
                            bgExec.ExecuteCommands(t, bgPids[i], inputs[bgPids[i]]);
                        bgWorld.UpdateTick(t);
                    },
                    writeSnapshot: sw => bgWorld.WriteSnapshot(sw));
            }
            catch
            {
                // 임시 파일 생성 실패 시에도 리플레이 기본 재생은 유지
            }
        }

        private void CleanupReplayTempFiles()
        {
            _seekIndex.Cancel();
            if (!string.IsNullOrEmpty(_replayTempFilePath))
            {
                try { if (System.IO.File.Exists(_replayTempFilePath)) System.IO.File.Delete(_replayTempFilePath); } catch { }
                try
                {
                    string snap = ReplaySnapshotFile.PathFor(_replayTempFilePath);
                    if (!string.IsNullOrEmpty(snap) && System.IO.File.Exists(snap)) System.IO.File.Delete(snap);
                }
                catch { }
                _replayTempFilePath = null;
            }
        }

        #region 사용자 커맨드 발행 (현재 조작 시점 플레이어)

        private LockstepClientNode ControlledClient => ViewedPlayerId == 2 ? _client2 : _client1;

        public void IssueMove(int[] unitIds, int targetXmm, int targetYmm, bool attackMove)
        {
            if (Mode != SessionMode.Live || unitIds == null || unitIds.Length == 0) return;
            var node = ControlledClient;
            node.Collector.SetSelectedUnits(unitIds);
            if (attackMove) node.Collector.AddAttackMoveCommand(targetXmm, targetYmm);
            else node.Collector.AddMoveCommand(targetXmm, targetYmm);
        }

        public void IssueAttack(int[] unitIds, int targetUnitId)
        {
            if (Mode != SessionMode.Live || unitIds == null || unitIds.Length == 0) return;
            var node = ControlledClient;
            node.Collector.SetSelectedUnits(unitIds);
            node.Collector.AddAttackCommand(targetUnitId);
        }

        public void IssueStop(int[] unitIds)
        {
            if (Mode != SessionMode.Live || unitIds == null || unitIds.Length == 0) return;
            var node = ControlledClient;
            node.Collector.SetSelectedUnits(unitIds);
            node.Collector.AddStopCommand();
        }

        public void IssueTrain(UnitKind kind)
        {
            if (Mode != SessionMode.Live) return;
            var node = ControlledClient;
            node.Collector.AddCommand(new TrainCommand { BuildingId = 0, UnitTypeId = (int)kind });
        }

        public void IssueGather(int[] unitIds, int resourceNodeId)
        {
            if (Mode != SessionMode.Live || unitIds == null || unitIds.Length == 0) return;
            var node = ControlledClient;
            node.Collector.SetSelectedUnits(unitIds);
            node.Collector.AddCommand(new GatherCommand { ResourceNodeId = resourceNodeId });
        }

        public void IssueBuild(int[] unitIds, UnitKind buildingKind, int targetXmm, int targetYmm)
        {
            if (Mode != SessionMode.Live) return;
            var node = ControlledClient;
            node.Collector.SetSelectedUnits(unitIds ?? Array.Empty<int>());
            node.Collector.AddCommand(new BuildCommand
            {
                BuildingTypeId = (int)buildingKind,
                GridX = targetXmm,
                GridY = targetYmm
            });
        }

        public void IssueConstructAssist(int[] unitIds, int buildingId)
        {
            if (Mode != SessionMode.Live || unitIds == null || unitIds.Length == 0) return;
            var node = ControlledClient;
            node.Collector.SetSelectedUnits(unitIds);
            node.Collector.AddCustomCommand(2, BitConverter.GetBytes(buildingId));
        }

        public void IssueHeal(int[] unitIds)
        {
            if (Mode != SessionMode.Live || unitIds == null || unitIds.Length == 0) return;
            var node = ControlledClient;
            node.Collector.SetSelectedUnits(unitIds);
            node.Collector.AddCustomCommand(1, Array.Empty<byte>());
        }

        public void IssueHoldPosition(int[] unitIds)
        {
            if (Mode != SessionMode.Live || unitIds == null || unitIds.Length == 0) return;
            var node = ControlledClient;
            node.Collector.SetSelectedUnits(unitIds);
            node.Collector.AddCommand(new HoldPositionCommand());
        }

        public void IssuePatrol(int[] unitIds, int targetXmm, int targetYmm)
        {
            if (Mode != SessionMode.Live || unitIds == null || unitIds.Length == 0) return;
            var node = ControlledClient;
            node.Collector.SetSelectedUnits(unitIds);
            node.Collector.AddCommand(new PatrolCommand { TargetX = targetXmm, TargetZ = targetYmm });
        }

        public void IssueFormationOrRetreat(int[] unitIds, byte mode)
        {
            if (Mode != SessionMode.Live || unitIds == null || unitIds.Length == 0) return;
            var node = ControlledClient;
            node.Collector.SetSelectedUnits(unitIds);
            node.Collector.AddCustomCommand(3, new[] { mode });
        }

        public void IssueSetRally(int targetXmm, int targetYmm)
        {
            if (Mode != SessionMode.Live) return;
            ControlledClient.Collector.AddCommand(new SetRallyCommand { BuildingId = 0, TargetX = targetXmm, TargetZ = targetYmm });
        }

        public void IssueCancelOrDestroyBuilding(int buildingId)
        {
            if (Mode != SessionMode.Live) return;
            ControlledClient.Collector.AddCustomCommand(4, BitConverter.GetBytes(buildingId));
        }

        public void IssueRepairBuilding(int buildingId)
        {
            if (Mode != SessionMode.Live) return;
            ControlledClient.Collector.AddCustomCommand(5, BitConverter.GetBytes(buildingId));
        }

        public void IssueAutoConstructAssist(int buildingId)
        {
            if (Mode != SessionMode.Live) return;
            ControlledClient.Collector.AddCustomCommand(6, BitConverter.GetBytes(buildingId));
        }

        public void IssueSetAutoPolicy(byte[] payload)
        {
            if (Mode != SessionMode.Live || payload == null || payload.Length < 8) return;
            ControlledClient.Collector.AddCustomCommand(7, payload);
        }

        public void IssueResearchAction(byte action, byte researchKind)
        {
            if (Mode != SessionMode.Live) return;
            ControlledClient.Collector.AddCustomCommand(8, new[] { action, researchKind });
        }

        public void IssueSetStance(int[] unitIds, UnitStance stance)
        {
            if (Mode != SessionMode.Live || unitIds == null || unitIds.Length == 0) return;
            var node = ControlledClient;
            node.Collector.SetSelectedUnits(unitIds);
            node.Collector.AddCustomCommand(9, new[] { (byte)stance });
        }

        public void IssueToggleBuildingAutoProd(int buildingId)
        {
            if (Mode != SessionMode.Live) return;
            ControlledClient.Collector.AddCustomCommand(10, BitConverter.GetBytes(buildingId));
        }

        public void IssueTrainAtBuilding(int buildingId)
        {
            if (Mode != SessionMode.Live) return;
            ControlledClient.Collector.AddCustomCommand(11, BitConverter.GetBytes(buildingId));
        }

        public void IssueSetRadialMix(bool autoOps, int[] mixPcts, bool autoJoin = true)
        {
            if (Mode != SessionMode.Live || mixPcts == null) return;
            int count = Math.Min(StarCraftSpecs.MaxMixSlots, mixPcts.Length);
            var payload = new byte[3 + count];
            payload[0] = (byte)(autoOps ? 1 : 0);
            payload[1] = (byte)(autoJoin ? 1 : 0);
            payload[2] = (byte)count;
            for (int i = 0; i < count; i++)
                payload[3 + i] = (byte)Math.Max(0, Math.Min(100, mixPcts[i]));
            ControlledClient.Collector.AddCustomCommand(12, payload);
        }

        public void IssueSetTriangleMix(bool autoOps, int infPct, int rngPct, int hvyPct, bool autoJoin = true)
            => IssueSetRadialMix(autoOps, new[] { infPct, rngPct, hvyPct, 70, 80, 65, 60, 50 }, autoJoin);

        public void IssueCancelPlannedBuild(byte index)
        {
            if (Mode != SessionMode.Live) return;
            ControlledClient.Collector.AddCustomCommand(13, new[] { index });
        }

        #endregion

        #region 프레임 업데이트

        public void Update(float deltaSeconds)
        {
            if (IsPaused) return;
            float scaledDt = deltaSeconds * SpeedMultiplier;

            if (Mode == SessionMode.Replay)
            {
                StepReplay(scaledDt);
                return;
            }

            if (_client1 == null || _client2 == null) return;

            // 서버 릴레이 펌프 (로컬 인메모리 세션이므로 묶음을 즉시 플러시해 2x/4x 배속에서도 지연 없이 동기화)
            _serverTransport.Poll();
            _room.Update();
            _room.FlushRelayNow();

            // 양측 AI 의사결정 (각 클라이언트가 실제 Lockstep 커맨드로 발행 → ServerRoom 중계 → 양 클라 동일 실행)
            if (P1AiEnabled && _client1.GameStarted && _client1.Rts.WinnerPlayerId == 0)
                RunSimpleAi(_client1, 1, ref _p1AiLastDecisionTick, ref _p1AiTrainIndex, ref _p1AiWaveCounter);
            if (P2AiEnabled && _client2.GameStarted && _client2.Rts.WinnerPlayerId == 0)
                RunSimpleAi(_client2, 2, ref _p2AiLastDecisionTick, ref _p2AiTrainIndex, ref _p2AiWaveCounter);

            _client1.Step(scaledDt);
            _client2.Step(scaledDt);

            _serverTransport.Poll();
            _room.Update();
            _room.FlushRelayNow();

            CompareClientHashes();
        }

        private void StepReplay(float dt)
        {
            if (_replayPlayer == null || _replayTick > _replayPlayer.FinalTick) return;
            const float tickDelta = 1f / SimulationConst.TickRate;
            _replayAccum += dt;

            int guard = 0;
            while (_replayAccum >= tickDelta && _replayTick <= _replayPlayer.FinalTick && guard++ < 8)
            {
                _replayAccum -= tickDelta;
                var inputs = _replayPlayer.GetHumanInputsForTick(_replayTick);
                var pids = new List<int>(inputs.Keys);
                pids.Sort();
                for (int i = 0; i < pids.Count; i++)
                    _replayExecutor.ExecuteCommands(_replayTick, pids[i], inputs[pids[i]]);

                _replayWorld.UpdateTick(_replayTick);

                if (_replayPlayer.TryGetExpectedHash(_replayTick, out uint expected))
                {
                    if (_replayWorld.ComputeStateHash() == expected) ReplayHashMatches++;
                    else ReplayHashMismatches++;
                }
                _replayTick++;
            }
        }

        private void RunSimpleAi(LockstepClientNode aiNode, int playerId, ref int lastDecisionTick, ref int trainIndex, ref int waveCounter)
        {
            int tick = aiNode.LastExecutedTick;
            if (tick <= lastDecisionTick || tick < 15) return;
            if (tick % 15 != 0) return;
            lastDecisionTick = tick;

            PlaytestAiController.Decide(
                aiNode.Rts,
                playerId,
                tick,
                ref trainIndex,
                ref waveCounter,
                new PlaytestAiController.CollectorSink(aiNode.Collector));
        }

        internal static bool TryFindBuildSpot(PlaytestRtsSystem rts, PlaytestRtsSystem.UnitState myBase, UnitKind kind, out int outX, out int outY)
            => PlaytestAiController.TryFindBuildSpot(rts, myBase, kind, out outX, out outY);

        private void CompareClientHashes()
        {
            int minTick = Math.Min(_client1.LastExecutedTick, _client2.LastExecutedTick);
            while (VerifiedTicks <= minTick)
            {
                if (_client1.TickHashes.TryGetValue(VerifiedTicks, out uint h1) &&
                    _client2.TickHashes.TryGetValue(VerifiedTicks, out uint h2))
                {
                    if (h1 != h2) DesyncCount++;
                    // 오래된 해시 캐시 정리
                    _client1.TickHashes.Remove(VerifiedTicks);
                    _client2.TickHashes.Remove(VerifiedTicks);
                    VerifiedTicks++;
                }
                else
                {
                    break;
                }
            }
        }

        private void PumpNetworkOnly()
        {
            _serverTransport.Poll();
            _room.Update();
            _client1.PollOnly();
            _client2.PollOnly();
        }

        internal static byte[] EncodeGameSettings(int totalPlayers, int simAiMask, RaceKind p1Race, MapKind map = MapKind.Hunters8P, RaceKind[] races = null, int[] teams = null)
        {
            var data = new byte[20];
            data[0] = (byte)Math.Max(2, Math.Min(PlaytestRtsSystem.MaxPlayers, totalPlayers));
            data[1] = (byte)((simAiMask >> 1) & 0xFF);
            for (int p = 1; p <= PlaytestRtsSystem.MaxPlayers; p++)
            {
                RaceKind rk = (races != null && p < races.Length) ? races[p] : (p == 1 ? p1Race : StarCraftSpecs.GetDefaultRaceForPlayer(p));
                data[1 + p] = (byte)rk;
            }
            data[10] = 2; // v2: 맵 + 팀 포함
            data[11] = (byte)map;
            for (int p = 1; p <= PlaytestRtsSystem.MaxPlayers; p++)
                data[11 + p] = (byte)((teams != null && p < teams.Length) ? Math.Max(0, Math.Min(2, teams[p])) : 0);
            return data;
        }

        internal static void ApplyStartConfigToSystem(PlaytestRtsSystem sys, GameStartMessage msg)
        {
            if (msg.GameSettingsData != null && msg.GameSettingsData.Length >= 11 && (msg.GameSettingsData[10] == 1 || msg.GameSettingsData[10] == 2))
            {
                sys.ActivePlayerCount = Math.Max(2, Math.Min(PlaytestRtsSystem.MaxPlayers, (int)msg.GameSettingsData[0]));
                sys.SimAiPlayerMask = ((int)msg.GameSettingsData[1]) << 1;
                for (int p = 1; p <= PlaytestRtsSystem.MaxPlayers; p++)
                    sys.ConfiguredRaces[p] = (RaceKind)Math.Max(0, Math.Min(2, (int)msg.GameSettingsData[1 + p]));
                if (msg.GameSettingsData[10] >= 2 && msg.GameSettingsData.Length >= 20)
                {
                    sys.SelectedMap = (MapKind)Math.Max(0, Math.Min(2, (int)msg.GameSettingsData[11]));
                    for (int p = 1; p <= PlaytestRtsSystem.MaxPlayers; p++)
                        sys.ConfiguredTeams[p] = msg.GameSettingsData[11 + p];
                }
                else
                {
                    sys.SelectedMap = MapKind.Hunters8P;
                    for (int p = 1; p <= PlaytestRtsSystem.MaxPlayers; p++) sys.ConfiguredTeams[p] = 0;
                }
                return;
            }

            int totalPlayers = msg.RosterPlayerIds?.Length ?? 2;
            sys.ActivePlayerCount = Math.Max(2, Math.Min(PlaytestRtsSystem.MaxPlayers, totalPlayers));
            for (int p = 1; p <= PlaytestRtsSystem.MaxPlayers; p++)
            {
                if (msg.RosterFactions != null && p - 1 < msg.RosterFactions.Length)
                    sys.ConfiguredRaces[p] = (RaceKind)Math.Max(0, Math.Min(2, msg.RosterFactions[p - 1]));
                else
                    sys.ConfiguredRaces[p] = StarCraftSpecs.GetDefaultRaceForPlayer(p);
            }
            sys.SimAiPlayerMask = 0;
        }

        internal static void RegisterHandlers(CommandExecutorCore exec, PlaytestRtsSystem sys)
        {
            exec.RegisterHandler(new PlaytestMoveHandler(sys));
            exec.RegisterHandler(new PlaytestAttackMoveHandler(sys));
            exec.RegisterHandler(new PlaytestAttackHandler(sys));
            exec.RegisterHandler(new PlaytestStopHandler(sys));
            exec.RegisterHandler(new PlaytestHoldPositionHandler(sys));
            exec.RegisterHandler(new PlaytestPatrolHandler(sys));
            exec.RegisterHandler(new PlaytestSetRallyHandler(sys));
            exec.RegisterHandler(new PlaytestCancelBuildHandler(sys));
            exec.RegisterHandler(new PlaytestDestroyBuildingHandler(sys));
            exec.RegisterHandler(new PlaytestTrainHandler(sys));
            exec.RegisterHandler(new PlaytestGatherHandler(sys));
            exec.RegisterHandler(new PlaytestBuildHandler(sys));
            exec.RegisterHandler(new PlaytestCustomHandler(sys));
        }

        private void StopInternal()
        {
            CleanupReplayTempFiles();
            _client1?.Stop();
            _client2?.Stop();
            _serverTransport?.Stop(false);
            _client1 = null;
            _client2 = null;
            _serverTransport = null;
            _room = null;
            _hub = null;
        }

        public void Dispose() => StopInternal();

        #endregion

        private sealed class LockstepClientNode
        {
            private readonly string _name;
            private readonly ITransport _transport;
            private readonly MessageHandlerCore _msgHandler = new MessageHandlerCore();
            private readonly LockstepManagerCore _lockstep = new LockstepManagerCore(inputDelay: 3, maxWaitTicks: 100, timeoutSeconds: 5f);
            private readonly LockstepRunnerCore _runner = new LockstepRunnerCore();
            private readonly CommandExecutorCore _executor = new CommandExecutorCore();
            private readonly HashSet<int> _readyPlayers = new HashSet<int>();
            private float _elapsed;

            public readonly SimulationWorld World = new SimulationWorld();
            public readonly PlaytestRtsSystem Rts;
            public readonly CommandCollectorCore Collector = new CommandCollectorCore();
            public readonly ReplayRecorderCore Recorder;
            public readonly Dictionary<int, uint> TickHashes = new Dictionary<int, uint>();

            public int PlayerId { get; private set; }
            public bool IsRoomMaster { get; private set; }
            public bool GameStarted { get; private set; }
            public GameStartMessage StartMsg { get; private set; }
            public int LastExecutedTick { get; private set; } = -1;
            public uint LastHash { get; private set; }
            public float InterpolationFactor => _lockstep.InterpolationFactor;

            public LockstepClientNode(string name, ITransport transport, bool recordReplay)
            {
                _name = name;
                _transport = transport;
                if (recordReplay) Recorder = new ReplayRecorderCore();

                Rts = new PlaytestRtsSystem(World.Random) { ActivePlayerCount = 2 };
                World.RegisterSystem(Rts);
                RegisterHandlers(_executor, Rts);

                _transport.PeerConnected += _ => SendJoin();
                _transport.DataReceived += (peerId, reader) => _msgHandler.HandleMessage(peerId, reader);

                _msgHandler.RegisterHandler(MessageType.JoinResponse, (_, r) =>
                {
                    var res = MessageSerializer.ReadData<JoinResponseMessage>(r);
                    if (res.Accepted)
                    {
                        PlayerId = res.PlayerId;
                        Collector.SetLocalPlayerId(PlayerId);
                    }
                });

                _msgHandler.RegisterHandler(MessageType.PlayerList, (_, r) =>
                {
                    var list = MessageSerializer.ReadData<PlayerListMessage>(r);
                    _readyPlayers.Clear();
                    if (list.Players != null)
                    {
                        foreach (var p in list.Players)
                        {
                            if (p.PlayerId == PlayerId) IsRoomMaster = p.IsHost;
                            if (p.IsReady) _readyPlayers.Add(p.PlayerId);
                        }
                    }
                });

                _msgHandler.RegisterHandler(MessageType.PlayerReady, (_, r) =>
                {
                    var pr = MessageSerializer.ReadData<PlayerReadyMessage>(r);
                    if (pr.IsReady) _readyPlayers.Add(pr.PlayerId);
                    else _readyPlayers.Remove(pr.PlayerId);
                });

                _msgHandler.RegisterHandler(MessageType.GameStart, (_, r) =>
                {
                    StartMsg = MessageSerializer.ReadData<GameStartMessage>(r);
                    StartMatch(StartMsg);
                });

                _msgHandler.RegisterHandler(MessageType.TickInput, (peerId, r) =>
                {
                    var ti = MessageSerializer.ReadData<TickInputMessage>(r);
                    _lockstep.ReceiveInput(ti.Tick, ti.PlayerId, ti.CommandData ?? Array.Empty<byte>(), peerId, false);
                });

                _lockstep.SetNetworkCallbacks(
                    sendTickInput: (tick, pid, data) =>
                    {
                        var w = _transport.GetWriter();
                        MessageSerializer.WriteMessage(w, MessageType.TickInput, new TickInputMessage
                        {
                            Tick = tick,
                            PlayerId = pid,
                            CommandData = data
                        });
                        _transport.SendToFirstPeer(w, DeliveryMethod.ReliableOrdered);
                    },
                    sendTickInputAck: null,
                    getLocalPlayerId: () => PlayerId);

                _runner.SetCommandCollector(() => Collector.FlushCommands());
                _runner.SetCommandExecutor((tick, pid, data) => _executor.ExecuteCommands(tick, pid, data));
                _runner.SetInputSubmitter(data => _lockstep.SubmitInput(data));
                _runner.SetGameLogicUpdater(tick => World.UpdateTick(tick));

                _lockstep.OnTickInputsReady += (tick, inputs) =>
                {
                    _runner.HandleTickInputsReady(tick, inputs);
                    Recorder?.RecordHumanTick(tick, inputs);
                };
                _lockstep.OnTickExecute += tick =>
                {
                    _runner.HandleTickExecute(tick);
                    uint hash = World.ComputeStateHash();
                    LastHash = hash;
                    TickHashes[tick] = hash;
                    Recorder?.RecordHash(tick, hash, null);
                    LastExecutedTick = tick;
                };
                _lockstep.OnInputRequired += tick => _runner.HandleInputRequired(tick);
            }

            public bool IsPlayerReady(int pid) => _readyPlayers.Contains(pid);
            public void Connect(string host, int port) => _transport.Connect(host, port);
            public void PollOnly() => _transport.Poll();
            public void Stop() => _transport.Stop(false);

            private void SendJoin()
            {
                var w = _transport.GetWriter();
                MessageSerializer.WriteMessage(w, MessageType.JoinRequest, new JoinRequestMessage
                {
                    PlayerName = _name,
                    Version = BuildVersion.Dev,
                    Password = "",
                    ProtocolVersion = NetworkConst.ProtocolVersion,
                    JoinToken = ""
                });
                _transport.SendToFirstPeer(w, DeliveryMethod.ReliableOrdered);
            }

            public void SendReady(bool ready)
            {
                var w = _transport.GetWriter();
                MessageSerializer.WriteMessage(w, MessageType.PlayerReady, new PlayerReadyMessage
                {
                    PlayerId = PlayerId,
                    IsReady = ready
                });
                _transport.SendToFirstPeer(w, DeliveryMethod.ReliableOrdered);
            }

            public void SendStartGameRequest(int[] driverIds, int totalPlayers, RaceKind p1Race, MapKind map = MapKind.Hunters8P, RaceKind[] races = null, int[] teamsArr = null)
            {
                int n = driverIds.Length;
                int clampedTotal = Math.Max(n, Math.Min(PlaytestRtsSystem.MaxPlayers, totalPlayers));
                int simAiMask = 0;
                for (int pid = 1; pid <= clampedTotal; pid++)
                {
                    if (Array.IndexOf(driverIds, pid) < 0)
                        simAiMask |= (1 << pid);
                }

                var factions = new int[n];
                var isAi = new int[n];
                var teams = new int[n];
                var colors = new int[n];
                for (int i = 0; i < n; i++)
                {
                    int pid = driverIds[i];
                    factions[i] = pid == 1 ? (int)p1Race : (int)StarCraftSpecs.GetDefaultRaceForPlayer(pid);
                    isAi[i] = 0;
                    teams[i] = i;
                    colors[i] = i;
                }

                var w = _transport.GetWriter();
                MessageSerializer.WriteMessage(w, MessageType.StartGameRequest, new StartGameRequestMessage
                {
                    Start = new GameStartMessage
                    {
                        RandomSeed = 0,
                        StartTick = 0,
                        TickRate = (int)SimulationConst.TickRate,
                        InputDelay = 3,
                        MapName = map.ToString(),
                        SpeedMultiplier = 1,
                        GameSettingsData = EncodeGameSettings(clampedTotal, simAiMask, p1Race, map, races, teamsArr),
                        RosterPlayerIds = driverIds,
                        RosterFactions = factions,
                        RosterIsAI = isAi,
                        RosterAiDifficulty = new int[n],
                        RosterTeamIds = teams,
                        RosterColorIndices = colors,
                    }
                });
                _transport.SendToFirstPeer(w, DeliveryMethod.ReliableOrdered);
            }

            private void StartMatch(GameStartMessage msg)
            {
                ApplyStartConfigToSystem(Rts, msg);
                World.Reset(msg.RandomSeed);
                var drivers = new List<int>(msg.RosterPlayerIds);
                Recorder?.StartRecording(msg, msg.MapName, BuildVersion.Current, "playtest-v1", DateTimeOffset.UtcNow.ToUnixTimeSeconds(), drivers);

                _runner.StartGame();
                _lockstep.StartLockstep(msg.InputDelay, msg.StartTick, drivers);
                for (int t = msg.StartTick; t <= msg.StartTick + msg.InputDelay; t++)
                    _lockstep.SubmitInputForTick(t, Array.Empty<byte>());
                GameStarted = true;
            }

            public void Step(float deltaTime)
            {
                _transport.Poll();
                if (!GameStarted) return;
                _elapsed += deltaTime;
                _lockstep.Tick(deltaTime, _elapsed);
            }
        }
    }
}
