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
        public RaceKind Player1Race { get; set; } = RaceKind.Terran;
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

            _client1.SendStartGameRequest(new[] { _client1.PlayerId, _client2.PlayerId }, ConfiguredPlayerCount, Player1Race);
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
            return true;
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

        internal static byte[] EncodeGameSettings(int totalPlayers, int simAiMask, RaceKind p1Race)
        {
            var data = new byte[11];
            data[0] = (byte)Math.Max(2, Math.Min(PlaytestRtsSystem.MaxPlayers, totalPlayers));
            data[1] = (byte)((simAiMask >> 1) & 0xFF);
            for (int p = 1; p <= PlaytestRtsSystem.MaxPlayers; p++)
                data[1 + p] = (byte)(p == 1 ? p1Race : StarCraftSpecs.GetDefaultRaceForPlayer(p));
            data[10] = 1;
            return data;
        }

        internal static void ApplyStartConfigToSystem(PlaytestRtsSystem sys, GameStartMessage msg)
        {
            if (msg.GameSettingsData != null && msg.GameSettingsData.Length >= 11 && msg.GameSettingsData[10] == 1)
            {
                sys.ActivePlayerCount = Math.Max(2, Math.Min(PlaytestRtsSystem.MaxPlayers, (int)msg.GameSettingsData[0]));
                sys.SimAiPlayerMask = ((int)msg.GameSettingsData[1]) << 1;
                for (int p = 1; p <= PlaytestRtsSystem.MaxPlayers; p++)
                    sys.ConfiguredRaces[p] = (RaceKind)Math.Max(0, Math.Min(2, (int)msg.GameSettingsData[1 + p]));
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

        private static void RegisterHandlers(CommandExecutorCore exec, PlaytestRtsSystem sys)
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

            public void SendStartGameRequest(int[] driverIds, int totalPlayers, RaceKind p1Race)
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
                        MapName = "Hunters8P",
                        SpeedMultiplier = 1,
                        GameSettingsData = EncodeGameSettings(clampedTotal, simAiMask, p1Race),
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
