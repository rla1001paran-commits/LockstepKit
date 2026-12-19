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
        private int _p2AiLastDecisionTick = -1;
        private int _p2AiTrainIndex;

        public SessionMode Mode { get; private set; } = SessionMode.Live;
        public int ViewedPlayerId { get; set; } = 1;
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
            _p2AiLastDecisionTick = -1;
            _p2AiTrainIndex = 0;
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

            _client1.SendStartGameRequest(new[] { _client1.PlayerId, _client2.PlayerId });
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
            _replaySystem = new PlaytestRtsSystem(_replayWorld.Random) { ActivePlayerCount = loaded.Start.RosterPlayerIds?.Length ?? 2 };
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
                RunSimpleAi(_client1, 1, ref _p1AiLastDecisionTick, ref _p1AiTrainIndex);
            if (P2AiEnabled && _client2.GameStarted && _client2.Rts.WinnerPlayerId == 0)
                RunSimpleAi(_client2, 2, ref _p2AiLastDecisionTick, ref _p2AiTrainIndex);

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

        private void RunSimpleAi(LockstepClientNode aiNode, int playerId, ref int lastDecisionTick, ref int trainIndex)
        {
            int tick = aiNode.LastExecutedTick;
            if (tick <= lastDecisionTick || tick < 15) return;
            if (tick % 15 != 0) return;
            lastDecisionTick = tick;

            var rts = aiNode.Rts;
            int enemyId = playerId == 1 ? 2 : 1;
            int res = rts.GetResource(playerId);
            var myBase = rts.FindBase(playerId);

            // 0) 유휴 일꾼 자동 채집 투입
            var idleWorkers = new List<int>();
            for (int i = 0; i < rts.Units.Count; i++)
            {
                var u = rts.Units[i];
                if (u.OwnerId == playerId && u.Hp > 0 && u.Kind == UnitKind.Worker && u.Order == UnitOrder.Idle)
                    idleWorkers.Add(u.Id);
            }
            if (idleWorkers.Count > 0 && myBase != null)
            {
                var rn = rts.FindNearestResourceNode(myBase.Xmm, myBase.Ymm, 220_000, playerId);
                if (rn != null)
                {
                    aiNode.Collector.SetSelectedUnits(idleWorkers.ToArray());
                    aiNode.Collector.AddCommand(new GatherCommand { ResourceNodeId = rn.Id });
                }
            }

            // 1) 경제·건설: 일꾼 확보 → 병영(Barracks) → 방어 포탑(Turret)
            int workers = rts.CountUnitsOfKind(playerId, UnitKind.Worker);
            int totalBarracks = rts.CountUnitsOfKind(playerId, UnitKind.Barracks, completedOnly: false);
            int readyBarracks = rts.CountUnitsOfKind(playerId, UnitKind.Barracks, completedOnly: true);
            int totalTurrets = rts.CountUnitsOfKind(playerId, UnitKind.Turret, completedOnly: false);

            if (myBase != null && totalBarracks == 0 && res >= PlaytestRtsSystem.GetUnitCost(UnitKind.Barracks))
            {
                if (TryFindBuildSpot(rts, myBase, UnitKind.Barracks, out int bx, out int by))
                {
                    aiNode.Collector.SetSelectedUnits(Array.Empty<int>());
                    aiNode.Collector.AddCommand(new BuildCommand { BuildingTypeId = (int)UnitKind.Barracks, GridX = bx, GridY = by });
                    res -= PlaytestRtsSystem.GetUnitCost(UnitKind.Barracks);
                }
            }
            else if (myBase != null && workers < 6 && res >= PlaytestRtsSystem.GetUnitCost(UnitKind.Worker))
            {
                aiNode.Collector.AddCommand(new TrainCommand { BuildingId = 0, UnitTypeId = (int)UnitKind.Worker });
                res -= PlaytestRtsSystem.GetUnitCost(UnitKind.Worker);
            }
            else if (myBase != null && totalBarracks >= 1 && totalTurrets < 2 && tick > 160 && res >= PlaytestRtsSystem.GetUnitCost(UnitKind.Turret) + 40)
            {
                if (TryFindBuildSpot(rts, myBase, UnitKind.Turret, out int tx, out int ty))
                {
                    aiNode.Collector.SetSelectedUnits(Array.Empty<int>());
                    aiNode.Collector.AddCommand(new BuildCommand { BuildingTypeId = (int)UnitKind.Turret, GridX = tx, GridY = ty });
                    res -= PlaytestRtsSystem.GetUnitCost(UnitKind.Turret);
                }
            }
            else if (myBase != null && totalBarracks < 2 && tick > 420 && res >= PlaytestRtsSystem.GetUnitCost(UnitKind.Barracks) + 60)
            {
                if (TryFindBuildSpot(rts, myBase, UnitKind.Barracks, out int bx, out int by))
                {
                    aiNode.Collector.SetSelectedUnits(Array.Empty<int>());
                    aiNode.Collector.AddCommand(new BuildCommand { BuildingTypeId = (int)UnitKind.Barracks, GridX = bx, GridY = by });
                    res -= PlaytestRtsSystem.GetUnitCost(UnitKind.Barracks);
                }
            }

            // 2) 병영 완공 시 병종 생산
            UnitKind[] cycle = playerId == 1
                ? new[] { UnitKind.Infantry, UnitKind.Heavy, UnitKind.Ranger, UnitKind.Infantry, UnitKind.Heavy }
                : new[] { UnitKind.Ranger, UnitKind.Infantry, UnitKind.Ranger, UnitKind.Heavy, UnitKind.Infantry };

            var want = cycle[trainIndex % cycle.Length];
            if (readyBarracks > 0 && res >= PlaytestRtsSystem.GetUnitCost(want) && rts.CountUnits(playerId) < 30)
            {
                aiNode.Collector.AddCommand(new TrainCommand { BuildingId = 0, UnitTypeId = (int)want });
                trainIndex++;
                res -= PlaytestRtsSystem.GetUnitCost(want);
            }

            // 3) 손상된 전투 아군 3기 이상이면 회복 스킬 사용 (CustomCommand)
            if (res >= PlaytestRtsSystem.HealCost && tick % 45 == 0)
            {
                var injured = new List<int>();
                for (int i = 0; i < rts.Units.Count; i++)
                {
                    var u = rts.Units[i];
                    if (u.OwnerId == playerId && u.Hp > 0 && PlaytestRtsSystem.IsCombatUnit(u.Kind) && u.Hp < u.MaxHp * 7 / 10)
                        injured.Add(u.Id);
                }
                if (injured.Count >= 3)
                {
                    aiNode.Collector.SetSelectedUnits(injured.ToArray());
                    aiNode.Collector.AddCustomCommand(1, Array.Empty<byte>());
                }
            }

            // 4) 본영 방어 또는 적 본영/주력 부대로 공격 이동 (전투 유닛만 출동, 일꾼 제외!)
            int wavePhase = playerId == 1 ? 0 : 15;
            if ((tick + wavePhase) % 45 == 0)
            {
                var enemyBase = rts.FindBase(enemyId);
                var squad = new List<int>();
                for (int i = 0; i < rts.Units.Count; i++)
                {
                    var u = rts.Units[i];
                    if (u.OwnerId == playerId && u.Hp > 0 && PlaytestRtsSystem.IsCombatUnit(u.Kind) && u.Order == UnitOrder.Idle)
                        squad.Add(u.Id);
                }

                PlaytestRtsSystem.UnitState threatNearBase = null;
                if (myBase != null)
                {
                    long threatRangeSq = 20_000L * 20_000L;
                    for (int i = 0; i < rts.Units.Count; i++)
                    {
                        var e = rts.Units[i];
                        if (e.OwnerId != enemyId || e.Hp <= 0) continue;
                        long dx = e.Xmm - myBase.Xmm;
                        long dy = e.Ymm - myBase.Ymm;
                        if (dx * dx + dy * dy <= threatRangeSq) { threatNearBase = e; break; }
                    }
                }

                if (threatNearBase != null && squad.Count >= 1)
                {
                    aiNode.Collector.SetSelectedUnits(squad.ToArray());
                    aiNode.Collector.AddAttackMoveCommand(threatNearBase.Xmm, threatNearBase.Ymm);
                }
                else if ((squad.Count >= 3 || (squad.Count >= 1 && (tick + wavePhase) % 90 == 0)) && enemyBase != null)
                {
                    aiNode.Collector.SetSelectedUnits(squad.ToArray());
                    aiNode.Collector.AddAttackMoveCommand(enemyBase.Xmm, enemyBase.Ymm);
                }
            }
        }

        internal static bool TryFindBuildSpot(PlaytestRtsSystem rts, PlaytestRtsSystem.UnitState myBase, UnitKind kind, out int outX, out int outY)
        {
            outX = 0; outY = 0;
            int dirX = myBase.Xmm < PlaytestRtsSystem.MapWidthMm / 2 ? 1 : -1;
            int dirY = myBase.Ymm < PlaytestRtsSystem.MapHeightMm / 2 ? 1 : -1;

            int[,] offsets = kind == UnitKind.Turret
                ? new[,] { { 9_200, 3_800 }, { 3_800, 9_200 }, { 10_200, -4_500 }, { -4_500, 10_200 }, { 9_800, 1_500 }, { 1_500, 9_800 } }
                : new[,] { { 7_500, -2_200 }, { -2_200, 7_500 }, { 7_500, -7_200 }, { -7_200, 7_500 }, { 8_500, 2_000 }, { 2_000, 8_500 } };

            for (int i = 0; i < offsets.GetLength(0); i++)
            {
                int cx = myBase.Xmm + dirX * offsets[i, 0];
                int cy = myBase.Ymm + dirY * offsets[i, 1];
                if (rts.CanPlaceBuilding(kind, cx, cy))
                {
                    outX = cx;
                    outY = cy;
                    return true;
                }
            }
            return false;
        }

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

        private static void RegisterHandlers(CommandExecutorCore exec, PlaytestRtsSystem sys)
        {
            exec.RegisterHandler(new PlaytestMoveHandler(sys));
            exec.RegisterHandler(new PlaytestAttackMoveHandler(sys));
            exec.RegisterHandler(new PlaytestAttackHandler(sys));
            exec.RegisterHandler(new PlaytestStopHandler(sys));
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

            public void SendStartGameRequest(int[] playerIds)
            {
                var w = _transport.GetWriter();
                MessageSerializer.WriteMessage(w, MessageType.StartGameRequest, new StartGameRequestMessage
                {
                    Start = new GameStartMessage
                    {
                        RandomSeed = 0,
                        StartTick = 0,
                        TickRate = (int)SimulationConst.TickRate,
                        InputDelay = 3,
                        MapName = "PlaytestArena",
                        SpeedMultiplier = 1,
                        RosterPlayerIds = playerIds,
                        RosterFactions = new int[playerIds.Length],
                        RosterIsAI = new int[playerIds.Length],
                        RosterAiDifficulty = new int[playerIds.Length],
                        RosterTeamIds = new[] { 0, 1 },
                        RosterColorIndices = new[] { 0, 1 },
                    }
                });
                _transport.SendToFirstPeer(w, DeliveryMethod.ReliableOrdered);
            }

            private void StartMatch(GameStartMessage msg)
            {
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
