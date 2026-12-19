using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using LiteNetLib;
using LockstepKit.Protocol;
using LockstepKit.Protocol.Messages;
using LockstepKit.Protocol.Transport;
using LockstepKit.Replay;
using LockstepKit.Simulation;
using LockstepKit.Simulation.Commands;
using LockstepKit.Simulation.Deterministic;
using LockstepKit.Simulation.Network;

namespace LockstepKit.Playtest
{
    /// <summary>
    /// 실제 <see cref="LiteNetLibTransport"/>(UDP)로 <c>LockstepKit.DedicatedServer</c>에 접속해
    /// 다른 프로세스 클라이언트와 락스텝 대전을 수행하는 네트워크 플레이테스트 세션.
    /// </summary>
    public sealed class NetworkPlaytestSession : IDisposable
    {
        private readonly string _host;
        private readonly int _port;
        private readonly string _playerName;
        private readonly int _expectedPlayers;
        private readonly LiteNetLibTransport _transport = new LiteNetLibTransport(new TransportConfig());
        private readonly MessageHandlerCore _msgHandler = new MessageHandlerCore();
        private readonly LockstepManagerCore _lockstep = new LockstepManagerCore(inputDelay: 3, maxWaitTicks: 100, timeoutSeconds: 10f);
        private readonly LockstepRunnerCore _runner = new LockstepRunnerCore();
        private readonly CommandExecutorCore _executor = new CommandExecutorCore();
        private readonly CommandCollectorCore _collector = new CommandCollectorCore();
        private readonly ReplayRecorderCore _recorder = new ReplayRecorderCore();

        private readonly SimulationWorld _world = new SimulationWorld();
        private readonly PlaytestRtsSystem _rts;

        private readonly List<PlayerInfo> _lobbyPlayers = new List<PlayerInfo>();
        private readonly HashSet<int> _readyPlayers = new HashSet<int>();
        private readonly Dictionary<int, uint> _localHashes = new Dictionary<int, uint>();
        private readonly Dictionary<int, Dictionary<int, uint>> _remoteHashes = new Dictionary<int, Dictionary<int, uint>>();
        private readonly List<PeerLinkInfo> _linkBuf = new List<PeerLinkInfo>(4);
        private readonly Dictionary<int, (int x, int y, int ticks)> _unitImmobileTracker = new Dictionary<int, (int x, int y, int ticks)>();
        private StreamWriter _tickCsv;
        private StreamWriter _syncLog;
        private bool _matchLoggedEnd;
        public string TickCsvPath { get; private set; }
        public string SyncLogPath { get; private set; }

        // 리플레이 재생 상태
        private ReplayPlayerCore _replayPlayer;
        private SimulationWorld _replayWorld;
        private PlaytestRtsSystem _replaySystem;
        private CommandExecutorCore _replayExecutor;
        private int _replayTick;
        private float _replayAccum;
        private byte[] _lastReplayBytes;

        private bool _readySent;
        private bool _startSent;
        private float _elapsed;
        private int _aiLastDecisionTick = -1;
        private int _aiTrainIndex;

        public SessionMode Mode { get; private set; } = SessionMode.Live;
        public int LocalPlayerId { get; private set; }
        public bool IsRoomMaster { get; private set; }
        public bool IsConnected { get; private set; }
        public bool GameStarted { get; private set; }
        public bool AiEnabled { get; set; }
        public int SpeedMultiplier { get; set; } = 1;
        public bool IsPaused { get; set; }

        public string ConnectionState { get; private set; } = "서버 접속 중...";
        public int PingMs { get; private set; } = -1;
        public int CurrentTick => Mode == SessionMode.Replay ? _replayTick : LastExecutedTick;
        public int LastExecutedTick { get; private set; } = -1;
        public int ReplayFinalTick => _replayPlayer?.FinalTick ?? 0;
        public uint LocalHash { get; private set; }
        public uint RemoteHash { get; private set; }
        public int LastComparedTick { get; private set; } = -1;
        public int VerifiedHashChecks { get; private set; }
        public int DesyncCount { get; private set; }
        public bool ServerReportedDesync { get; private set; }
        public uint ReplayHash => _replayWorld?.ComputeStateHash() ?? 0;
        public int ReplayHashMatches { get; private set; }
        public int ReplayHashMismatches { get; private set; }
        public bool HasRecordedReplay => _lastReplayBytes != null || LastExecutedTick > 5;
        public uint MatchSeed { get; private set; }

        public PlaytestRtsSystem ActiveSystem => Mode == SessionMode.Replay ? _replaySystem : _rts;

        public float InterpolationFactor => Mode == SessionMode.Replay
            ? Math.Min(1f, Math.Max(0f, _replayAccum * SimulationConst.TickRate))
            : _lockstep.InterpolationFactor;

        public NetworkPlaytestSession(string host, int port, string playerName, bool aiEnabled, string logDir = null, int expectedPlayers = 2)
        {
            _host = host;
            _port = port;
            _playerName = playerName;
            _expectedPlayers = Math.Max(2, expectedPlayers);
            AiEnabled = aiEnabled;

            InitLogs(logDir);

            CommandSerializer.WarmupFormatters();
            _rts = new PlaytestRtsSystem(_world.Random);
            _world.RegisterSystem(_rts);
            RegisterHandlers(_executor, _rts);

            _transport.PeerConnected += _ =>
            {
                IsConnected = true;
                ConnectionState = $"서버 연결됨 ({_host}:{_port}) — 입장 요청 중...";
                WriteSyncLog(ConnectionState);
                SendJoin();
            };

            _transport.PeerDisconnected += (_, reason) =>
            {
                IsConnected = false;
                ConnectionState = $"서버 연결 끊김 ({reason})";
                WriteSyncLog(ConnectionState);
            };

            _transport.DataReceived += (peerId, reader) => _msgHandler.HandleMessage(peerId, reader);

            _msgHandler.RegisterHandler(MessageType.JoinResponse, (_, r) =>
            {
                var res = MessageSerializer.ReadData<JoinResponseMessage>(r);
                if (!res.Accepted)
                {
                    ConnectionState = $"입장 거절: {res.RejectReason}";
                    return;
                }
                LocalPlayerId = res.PlayerId;
                _collector.SetLocalPlayerId(LocalPlayerId);
                ConnectionState = $"로비 입장 완료 (P{LocalPlayerId}) — 상대 대기 중...";
                WriteSyncLog($"JoinResponse accepted=true playerId={LocalPlayerId} isDedicated={res.IsDedicatedServer}");
            });

            _msgHandler.RegisterHandler(MessageType.PlayerList, (_, r) =>
            {
                var list = MessageSerializer.ReadData<PlayerListMessage>(r);
                _lobbyPlayers.Clear();
                _readyPlayers.Clear();
                if (list.Players != null)
                {
                    for (int i = 0; i < list.Players.Length; i++)
                    {
                        var p = list.Players[i];
                        _lobbyPlayers.Add(p);
                        if (p.PlayerId == LocalPlayerId) IsRoomMaster = p.IsHost;
                        if (p.IsReady) _readyPlayers.Add(p.PlayerId);
                    }
                }
                TryAdvanceLobby();
            });

            _msgHandler.RegisterHandler(MessageType.PlayerReady, (_, r) =>
            {
                var pr = MessageSerializer.ReadData<PlayerReadyMessage>(r);
                if (pr.IsReady) _readyPlayers.Add(pr.PlayerId);
                else _readyPlayers.Remove(pr.PlayerId);
                TryAdvanceLobby();
            });

            _msgHandler.RegisterHandler(MessageType.GameStart, (_, r) =>
            {
                var msg = MessageSerializer.ReadData<GameStartMessage>(r);
                StartMatch(msg);
            });

            _msgHandler.RegisterHandler(MessageType.TickInput, (peerId, r) =>
            {
                var ti = MessageSerializer.ReadData<TickInputMessage>(r);
                _lockstep.ReceiveInput(ti.Tick, ti.PlayerId, ti.CommandData ?? Array.Empty<byte>(), peerId, false);
            });

            _msgHandler.RegisterHandler(MessageType.StateHash, (_, r) =>
            {
                var sh = MessageSerializer.ReadData<StateHashMessage>(r);
                if (sh.PlayerId == LocalPlayerId) return;
                RemoteHash = sh.Hash;
                if (!_remoteHashes.TryGetValue(sh.Tick, out var map))
                {
                    map = new Dictionary<int, uint>(4);
                    _remoteHashes[sh.Tick] = map;
                }
                map[sh.PlayerId] = sh.Hash;
                CheckHashPair(sh.Tick);
            });

            _msgHandler.RegisterHandler(MessageType.DesyncDetected, (_, r) =>
            {
                var d = MessageSerializer.ReadData<DesyncDetectedMessage>(r);
                ServerReportedDesync = true;
                DesyncCount++;
                ConnectionState = $"서버 Desync 감지! Tick={d.Tick}";
                WriteSyncLog($"[DESYNC][SERVER] Tick={d.Tick}");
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
                getLocalPlayerId: () => LocalPlayerId);

            _runner.SetCommandCollector(() => _collector.FlushCommands());
            _runner.SetCommandExecutor((tick, pid, data) => _executor.ExecuteCommands(tick, pid, data));
            _runner.SetInputSubmitter(data => _lockstep.SubmitInput(data));
            _runner.SetGameLogicUpdater(tick => _world.UpdateTick(tick));

            _lockstep.OnTickInputsReady += (tick, inputs) =>
            {
                _runner.HandleTickInputsReady(tick, inputs);
                _recorder.RecordHumanTick(tick, inputs);
            };

            _lockstep.OnTickExecute += tick =>
            {
                _runner.HandleTickExecute(tick);
                uint hash = _world.ComputeStateHash();
                LocalHash = hash;
                LastExecutedTick = tick;
                _recorder.RecordHash(tick, hash, null);

                _tickCsv?.WriteLine(
                    $"{tick},0x{hash:X8},{PingMs},{_rts.CountUnits(1)},{_rts.CountUnits(2)},{_rts.CountUnits(3)},{_rts.CountUnits(4)},{_rts.GetResource(1)},{_rts.GetResource(2)},{_rts.GetResource(3)},{_rts.GetResource(4)},{_rts.WinnerPlayerId}");
                if (tick % 20 == 0) _tickCsv?.Flush();

                if (LocalPlayerId == 1 && _rts.WinnerPlayerId == 0)
                    TrackStuckUnitsForLog(tick);

                if (!_matchLoggedEnd && _rts.WinnerPlayerId != 0)
                {
                    _matchLoggedEnd = true;
                    string winText = _rts.WinnerPlayerId > 0 ? $"Player{_rts.WinnerPlayerId}" : "Draw";
                    WriteSyncLog($"MatchFinished tick={tick} winner={winText} finalHash=0x{hash:X8} verifiedChecks={VerifiedHashChecks} desyncs={DesyncCount}");
                    _tickCsv?.Flush();
                }

                // 20틱(1초)마다 데디 서버에 상태 해시 보고 → 서버 대조 + 상대 클라 중계
                if (tick % 20 == 0)
                {
                    _localHashes[tick] = hash;
                    var w = _transport.GetWriter();
                    MessageSerializer.WriteMessage(w, MessageType.StateHash, new StateHashMessage
                    {
                        Tick = tick,
                        PlayerId = LocalPlayerId,
                        Hash = hash
                    });
                    _transport.SendToFirstPeer(w, DeliveryMethod.ReliableOrdered);
                    CheckHashPair(tick);
                }
            };

            _lockstep.OnInputRequired += tick => _runner.HandleInputRequired(tick);

            _transport.Connect(_host, _port);
        }

        private void SendJoin()
        {
            var w = _transport.GetWriter();
            MessageSerializer.WriteMessage(w, MessageType.JoinRequest, new JoinRequestMessage
            {
                PlayerName = _playerName,
                Version = BuildVersion.Dev,
                Password = "",
                ProtocolVersion = NetworkConst.ProtocolVersion,
                JoinToken = ""
            });
            _transport.SendToFirstPeer(w, DeliveryMethod.ReliableOrdered);
        }

        private void TryAdvanceLobby()
        {
            if (GameStarted || LocalPlayerId <= 0) return;

            // 방장이 아니면 자동으로 Ready 전송
            if (!IsRoomMaster && !_readySent)
            {
                _readySent = true;
                var w = _transport.GetWriter();
                MessageSerializer.WriteMessage(w, MessageType.PlayerReady, new PlayerReadyMessage
                {
                    PlayerId = LocalPlayerId,
                    IsReady = true
                });
                _transport.SendToFirstPeer(w, DeliveryMethod.ReliableOrdered);
                ConnectionState = $"준비 완료 (P{LocalPlayerId}) — 방장 시작 대기 중...";
                return;
            }

            // 방장이면 기대 인원 전원 입장 + 전원 Ready 확인 즉시 게임 시작 요청
            if (IsRoomMaster && !_startSent && _lobbyPlayers.Count >= _expectedPlayers)
            {
                bool allReady = true;
                foreach (var p in _lobbyPlayers)
                {
                    if (p.PlayerId == LocalPlayerId || p.IsObserver || p.IsNonPlayer) continue;
                    if (!_readyPlayers.Contains(p.PlayerId)) { allReady = false; break; }
                }
                if (!allReady)
                {
                    ConnectionState = $"방장 (P{LocalPlayerId}) — {_lobbyPlayers.Count}/{_expectedPlayers}명 준비 대기 중...";
                    return;
                }

                _startSent = true;
                var ids = new int[_lobbyPlayers.Count];
                var teams = new int[_lobbyPlayers.Count];
                var colors = new int[_lobbyPlayers.Count];
                for (int i = 0; i < _lobbyPlayers.Count; i++)
                {
                    ids[i] = _lobbyPlayers[i].PlayerId;
                    teams[i] = PlaytestRtsSystem.GetTeamId(ids[i]);
                    colors[i] = i;
                }

                var w = _transport.GetWriter();
                MessageSerializer.WriteMessage(w, MessageType.StartGameRequest, new StartGameRequestMessage
                {
                    Start = new GameStartMessage
                    {
                        RandomSeed = 0, // 데디 서버가 권위 시드 생성
                        StartTick = 0,
                        TickRate = (int)SimulationConst.TickRate,
                        InputDelay = 3,
                        MapName = _expectedPlayers >= 4 ? "Dedicated2v2River" : "DedicatedArena",
                        SpeedMultiplier = 1,
                        RosterPlayerIds = ids,
                        RosterFactions = new int[ids.Length],
                        RosterIsAI = new int[ids.Length],
                        RosterAiDifficulty = new int[ids.Length],
                        RosterTeamIds = teams,
                        RosterColorIndices = colors,
                    }
                });
                _transport.SendToFirstPeer(w, DeliveryMethod.ReliableOrdered);
                ConnectionState = $"게임 시작 요청 전송 ({_lobbyPlayers.Count}인) — 서버 응답 대기 중...";
            }
            else if (IsRoomMaster && !_startSent)
            {
                ConnectionState = $"방장 (P{LocalPlayerId}) — 참가자 대기 중 ({_lobbyPlayers.Count}/{_expectedPlayers})...";
            }
        }

        private void StartMatch(GameStartMessage msg)
        {
            MatchSeed = msg.RandomSeed;
            _rts.ActivePlayerCount = msg.RosterPlayerIds?.Length ?? _expectedPlayers;
            _world.Reset(msg.RandomSeed);

            var drivers = new List<int>(msg.RosterPlayerIds);
            _recorder.StartRecording(msg, msg.MapName, BuildVersion.Current, "net-playtest-v2-2v2",
                DateTimeOffset.UtcNow.ToUnixTimeSeconds(), drivers);

            _runner.StartGame();
            _lockstep.StartLockstep(msg.InputDelay, msg.StartTick, drivers);
            for (int t = msg.StartTick; t <= msg.StartTick + msg.InputDelay; t++)
                _lockstep.SubmitInputForTick(t, Array.Empty<byte>());

            GameStarted = true;
            ConnectionState = $"1:1:1:1 개인전 (P{LocalPlayerId} · UDP {_host}:{_port} · seed={MatchSeed})";
            WriteSyncLog($"GameStart seed={MatchSeed} startTick={msg.StartTick} tickRate={msg.TickRate} inputDelay={msg.InputDelay} drivers=[{string.Join(",", drivers)}]");
        }

        private void CheckHashPair(int tick)
        {
            int expectedPeers = Math.Max(1, _rts.ActivePlayerCount - 1);
            if (_localHashes.TryGetValue(tick, out uint lh) && _remoteHashes.TryGetValue(tick, out var map) && map.Count >= expectedPeers)
            {
                bool allMatch = true;
                uint sampleRemote = lh;
                foreach (var kv in map)
                {
                    sampleRemote = kv.Value;
                    if (kv.Value != lh) { allMatch = false; DesyncCount++; }
                }
                VerifiedHashChecks++;
                LastComparedTick = tick;
                WriteSyncLog($"HashCheck tick={tick} local=0x{lh:X8} peers={map.Count} sampleRemote=0x{sampleRemote:X8} result={(allMatch ? "OK" : "MISMATCH")} ping={PingMs}ms");
                _localHashes.Remove(tick);
                _remoteHashes.Remove(tick);
            }
        }

        private void InitLogs(string logDir)
        {
            if (string.IsNullOrEmpty(logDir)) return;
            try
            {
                Directory.CreateDirectory(logDir);
                string safeName = string.IsNullOrEmpty(_playerName) ? "Client" : _playerName;
                foreach (char c in Path.GetInvalidFileNameChars()) safeName = safeName.Replace(c, '_');
                TickCsvPath = Path.Combine(logDir, $"ticks_{safeName}.csv");
                SyncLogPath = Path.Combine(logDir, $"sync_{safeName}.log");

                _tickCsv = new StreamWriter(TickCsvPath, false, new UTF8Encoding(false));
                _tickCsv.WriteLine("tick,local_hash,ping_ms,p1_units,p2_units,p3_units,p4_units,p1_res,p2_res,p3_res,p4_res,winner");
                _tickCsv.Flush();

                _syncLog = new StreamWriter(SyncLogPath, false, new UTF8Encoding(false)) { AutoFlush = true };
                WriteSyncLog($"ClientStart name={_playerName} target={_host}:{_port} ai={AiEnabled} expectedPlayers={_expectedPlayers}");
            }
            catch
            {
                _tickCsv = null;
                _syncLog = null;
            }
        }

        private void TrackStuckUnitsForLog(int tick)
        {
            if (_syncLog == null) return;
            var units = _rts.Units;
            for (int i = 0; i < units.Count; i++)
            {
                var u = units[i];
                if (u.Hp <= 0 || PlaytestRtsSystem.IsBuilding(u.Kind)) continue;
                bool activeWork = u.GatherWorkTicks > 0 || u.CooldownLeft > 0;
                if (activeWork)
                {
                    _unitImmobileTracker[u.Id] = (u.Xmm, u.Ymm, 0);
                    continue;
                }

                if (!_unitImmobileTracker.TryGetValue(u.Id, out var st))
                    st = (u.Xmm, u.Ymm, 0);

                if (Math.Abs(u.Xmm - st.x) + Math.Abs(u.Ymm - st.y) >= 1_500)
                {
                    _unitImmobileTracker[u.Id] = (u.Xmm, u.Ymm, 0);
                    continue;
                }

                int nt = st.ticks + 1;
                _unitImmobileTracker[u.Id] = (st.x, st.y, nt);
                if (nt == 140 || (nt > 140 && (nt - 140) % 200 == 0))
                {
                    int tx = u.Xmm / TerrainMap.TileSizeMm;
                    int ty = u.Ymm / TerrainMap.TileSizeMm;
                    var tile = _rts.Terrain.GetTile(tx, ty);
                    string wp = (u.Path.Count > 0 && u.PathIndex < u.Path.Count)
                        ? $"({u.Path[u.PathIndex].X},{u.Path[u.PathIndex].Y})[{u.PathIndex}/{u.Path.Count}]"
                        : $"none({u.Path.Count})";
                    WriteSyncLog(
                        $"[STUCK_UNIT] tick={tick} id={u.Id} owner=P{u.OwnerId} kind={u.Kind} order={u.Order} " +
                        $"pos=({u.Xmm},{u.Ymm}) tile=({tx},{ty},{tile},H={u.HeightLevel}) " +
                        $"target=({u.TargetXmm},{u.TargetYmm}) wp={wp} stuck={u.StuckTicks} prog={u.ProgressTicks} immobile={nt}t");
                }
            }
        }

        private void WriteSyncLog(string message)
        {
            _syncLog?.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] {message}");
        }

        public bool StartReplayFromCurrentMatch()
        {
            if (Mode == SessionMode.Live && LastExecutedTick > 0)
            {
                _recorder.StopRecording(LastExecutedTick);
                var data = _recorder.BuildData();
                _lastReplayBytes = ReplaySerializer.Serialize(data);
            }

            if (_lastReplayBytes == null || _lastReplayBytes.Length == 0)
                return false;

            var loaded = ReplaySerializer.Deserialize(_lastReplayBytes);
            var player = new ReplayPlayerCore();
            if (!player.Load(loaded)) return false;

            _replayPlayer = player;
            _replayWorld = new SimulationWorld();
            _replaySystem = new PlaytestRtsSystem(_replayWorld.Random) { ActivePlayerCount = loaded.Start.RosterPlayerIds?.Length ?? _expectedPlayers };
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

        #region 커맨드 발행

        public void IssueMove(int[] unitIds, int targetXmm, int targetYmm, bool attackMove)
        {
            if (Mode != SessionMode.Live || !GameStarted || unitIds == null || unitIds.Length == 0) return;
            _collector.SetSelectedUnits(unitIds);
            if (attackMove) _collector.AddAttackMoveCommand(targetXmm, targetYmm);
            else _collector.AddMoveCommand(targetXmm, targetYmm);
        }

        public void IssueAttack(int[] unitIds, int targetUnitId)
        {
            if (Mode != SessionMode.Live || !GameStarted || unitIds == null || unitIds.Length == 0) return;
            _collector.SetSelectedUnits(unitIds);
            _collector.AddAttackCommand(targetUnitId);
        }

        public void IssueStop(int[] unitIds)
        {
            if (Mode != SessionMode.Live || !GameStarted || unitIds == null || unitIds.Length == 0) return;
            _collector.SetSelectedUnits(unitIds);
            _collector.AddStopCommand();
        }

        public void IssueTrain(UnitKind kind)
        {
            if (Mode != SessionMode.Live || !GameStarted) return;
            _collector.AddCommand(new TrainCommand { BuildingId = 0, UnitTypeId = (int)kind });
        }

        public void IssueGather(int[] unitIds, int resourceNodeId)
        {
            if (Mode != SessionMode.Live || !GameStarted || unitIds == null || unitIds.Length == 0) return;
            _collector.SetSelectedUnits(unitIds);
            _collector.AddCommand(new GatherCommand { ResourceNodeId = resourceNodeId });
        }

        public void IssueBuild(int[] unitIds, UnitKind buildingKind, int targetXmm, int targetYmm)
        {
            if (Mode != SessionMode.Live || !GameStarted) return;
            _collector.SetSelectedUnits(unitIds ?? Array.Empty<int>());
            _collector.AddCommand(new BuildCommand
            {
                BuildingTypeId = (int)buildingKind,
                GridX = targetXmm,
                GridY = targetYmm
            });
        }

        public void IssueConstructAssist(int[] unitIds, int buildingId)
        {
            if (Mode != SessionMode.Live || !GameStarted || unitIds == null || unitIds.Length == 0) return;
            _collector.SetSelectedUnits(unitIds);
            _collector.AddCustomCommand(2, BitConverter.GetBytes(buildingId));
        }

        public void IssueHeal(int[] unitIds)
        {
            if (Mode != SessionMode.Live || !GameStarted || unitIds == null || unitIds.Length == 0) return;
            _collector.SetSelectedUnits(unitIds);
            _collector.AddCustomCommand(1, Array.Empty<byte>());
        }

        #endregion

        public void Update(float deltaSeconds)
        {
            _transport.Poll();
            _transport.CollectPeerLinks(_linkBuf);
            PingMs = _linkBuf.Count > 0 ? _linkBuf[0].PingMs : -1;

            if (IsPaused) return;
            float scaledDt = deltaSeconds * SpeedMultiplier;

            if (Mode == SessionMode.Replay)
            {
                StepReplay(scaledDt);
                return;
            }

            if (!GameStarted) return;

            if (AiEnabled && _rts.WinnerPlayerId == 0)
                RunLocalAi();

            _elapsed += scaledDt;
            _lockstep.Tick(scaledDt, _elapsed);
        }

        private void RunLocalAi()
        {
            int tick = LastExecutedTick;
            if (tick <= _aiLastDecisionTick || tick < 15) return;
            if (tick % 15 != 0) return;
            _aiLastDecisionTick = tick;

            int playerId = LocalPlayerId;
            int res = _rts.GetResource(playerId);
            var myBase = _rts.FindBase(playerId);

            // 0) 유휴 일꾼 자동 채집 투입
            var idleWorkers = new List<int>();
            for (int i = 0; i < _rts.Units.Count; i++)
            {
                var u = _rts.Units[i];
                if (u.OwnerId == playerId && u.Hp > 0 && u.Kind == UnitKind.Worker && u.Order == UnitOrder.Idle)
                    idleWorkers.Add(u.Id);
            }
            if (idleWorkers.Count > 0 && myBase != null)
            {
                var rn = _rts.FindNearestResourceNode(myBase.Xmm, myBase.Ymm, 220_000, playerId);
                if (rn != null)
                {
                    _collector.SetSelectedUnits(idleWorkers.ToArray());
                    _collector.AddCommand(new GatherCommand { ResourceNodeId = rn.Id });
                }
            }

            // 1) 경제·건설: 1차 병영 건설 → 일꾼 6기 확보 → 고지 경사로 포탑 2기 → 2차 병영 증설
            int workers = _rts.CountUnitsOfKind(playerId, UnitKind.Worker);
            int totalBarracks = _rts.CountUnitsOfKind(playerId, UnitKind.Barracks, completedOnly: false);
            int readyBarracks = _rts.CountUnitsOfKind(playerId, UnitKind.Barracks, completedOnly: true);
            int totalTurrets = _rts.CountUnitsOfKind(playerId, UnitKind.Turret, completedOnly: false);

            if (myBase != null && totalBarracks == 0 && res >= PlaytestRtsSystem.GetUnitCost(UnitKind.Barracks))
            {
                if (PlaytestSession.TryFindBuildSpot(_rts, myBase, UnitKind.Barracks, out int bx, out int by))
                {
                    _collector.SetSelectedUnits(Array.Empty<int>());
                    _collector.AddCommand(new BuildCommand { BuildingTypeId = (int)UnitKind.Barracks, GridX = bx, GridY = by });
                    res -= PlaytestRtsSystem.GetUnitCost(UnitKind.Barracks);
                }
            }
            else if (myBase != null && workers < 6 && res >= PlaytestRtsSystem.GetUnitCost(UnitKind.Worker))
            {
                _collector.AddCommand(new TrainCommand { BuildingId = 0, UnitTypeId = (int)UnitKind.Worker });
                res -= PlaytestRtsSystem.GetUnitCost(UnitKind.Worker);
            }
            else if (myBase != null && totalBarracks >= 1 && totalTurrets < 2 && tick > 150 && res >= PlaytestRtsSystem.GetUnitCost(UnitKind.Turret) + 40)
            {
                if (PlaytestSession.TryFindBuildSpot(_rts, myBase, UnitKind.Turret, out int tx, out int ty))
                {
                    _collector.SetSelectedUnits(Array.Empty<int>());
                    _collector.AddCommand(new BuildCommand { BuildingTypeId = (int)UnitKind.Turret, GridX = tx, GridY = ty });
                    res -= PlaytestRtsSystem.GetUnitCost(UnitKind.Turret);
                }
            }
            else if (myBase != null && totalBarracks < 2 && tick > 450 && res >= PlaytestRtsSystem.GetUnitCost(UnitKind.Barracks) + 80)
            {
                if (PlaytestSession.TryFindBuildSpot(_rts, myBase, UnitKind.Barracks, out int bx, out int by))
                {
                    _collector.SetSelectedUnits(Array.Empty<int>());
                    _collector.AddCommand(new BuildCommand { BuildingTypeId = (int)UnitKind.Barracks, GridX = bx, GridY = by });
                    res -= PlaytestRtsSystem.GetUnitCost(UnitKind.Barracks);
                }
            }

            // 2) 병영 완공 후 플레이어별 병종 생산
            UnitKind[] cycle;
            switch (playerId)
            {
                case 1: cycle = new[] { UnitKind.Infantry, UnitKind.Heavy, UnitKind.Ranger, UnitKind.Infantry }; break;
                case 2: cycle = new[] { UnitKind.Ranger, UnitKind.Infantry, UnitKind.Ranger, UnitKind.Heavy }; break;
                case 3: cycle = new[] { UnitKind.Ranger, UnitKind.Heavy, UnitKind.Infantry, UnitKind.Ranger }; break;
                default: cycle = new[] { UnitKind.Infantry, UnitKind.Infantry, UnitKind.Heavy, UnitKind.Ranger }; break;
            }

            var want = cycle[_aiTrainIndex % cycle.Length];
            if (readyBarracks > 0 && res >= PlaytestRtsSystem.GetUnitCost(want) && _rts.CountUnits(playerId) < 30)
            {
                _collector.AddCommand(new TrainCommand { BuildingId = 0, UnitTypeId = (int)want });
                _aiTrainIndex++;
                res -= PlaytestRtsSystem.GetUnitCost(want);
            }

            if (res >= PlaytestRtsSystem.HealCost && tick % 45 == 0)
            {
                var injured = new List<int>();
                for (int i = 0; i < _rts.Units.Count; i++)
                {
                    var u = _rts.Units[i];
                    if (u.OwnerId == playerId && u.Hp > 0 && PlaytestRtsSystem.IsCombatUnit(u.Kind) && u.Hp < u.MaxHp * 7 / 10)
                        injured.Add(u.Id);
                }
                if (injured.Count >= 3)
                {
                    _collector.SetSelectedUnits(injured.ToArray());
                    _collector.AddCustomCommand(1, Array.Empty<byte>());
                }
            }

            int wavePhase = (playerId - 1) * 10;
            if ((tick + wavePhase) % 40 == 0)
            {
                int refX = myBase != null ? myBase.Xmm : ((playerId == 1 || playerId == 3) ? 16_000 : 112_000);
                int refY = myBase != null ? myBase.Ymm : (playerId <= 2 ? 16_000 : 112_000);
                var enemyBase = _rts.FindNearestEnemyBase(playerId, refX, refY);

                var idleSquad = new List<int>();
                int myCenterUnits = 0;
                int enemyCenterUnits = 0;
                const int cx = PlaytestRtsSystem.MapWidthMm / 2;
                const int cy = PlaytestRtsSystem.MapHeightMm / 2;
                const long centerRadiusSq = 28_000L * 28_000L;

                PlaytestRtsSystem.UnitState threatNearBase = null;
                long threatRangeSq = 24_000L * 24_000L;

                for (int i = 0; i < _rts.Units.Count; i++)
                {
                    var u = _rts.Units[i];
                    if (u.Hp <= 0) continue;

                    if (u.OwnerId == playerId && PlaytestRtsSystem.IsCombatUnit(u.Kind) && u.Order == UnitOrder.Idle)
                        idleSquad.Add(u.Id);

                    long cdx = u.Xmm - cx, cdy = u.Ymm - cy;
                    if (cdx * cdx + cdy * cdy <= centerRadiusSq)
                    {
                        if (!PlaytestRtsSystem.IsEnemy(playerId, u.OwnerId) && PlaytestRtsSystem.IsCombatUnit(u.Kind)) myCenterUnits++;
                        else if (PlaytestRtsSystem.IsEnemy(playerId, u.OwnerId)) enemyCenterUnits++;
                    }

                    if (myBase != null && threatNearBase == null && PlaytestRtsSystem.IsEnemy(playerId, u.OwnerId))
                    {
                        long bdx = u.Xmm - myBase.Xmm, bdy = u.Ymm - myBase.Ymm;
                        if (bdx * bdx + bdy * bdy <= threatRangeSq) threatNearBase = u;
                    }
                }

                if (threatNearBase != null && idleSquad.Count >= 1)
                {
                    _collector.SetSelectedUnits(idleSquad.ToArray());
                    _collector.AddAttackMoveCommand(threatNearBase.Xmm, threatNearBase.Ymm);
                }
                else if (idleSquad.Count >= 2 || (idleSquad.Count >= 1 && (tick + wavePhase) % 80 == 0))
                {
                    bool pushEnemyBase = (enemyCenterUnits == 0 && myCenterUnits >= 8 && tick > 320 && enemyBase != null);
                    int tx = pushEnemyBase ? enemyBase.Xmm : cx + ((playerId % 2 == 0 ? 1 : -1) * 3_000);
                    int ty = pushEnemyBase ? enemyBase.Ymm : cy + ((playerId <= 2 ? -1 : 1) * 3_000);
                    _collector.SetSelectedUnits(idleSquad.ToArray());
                    _collector.AddAttackMoveCommand(tx, ty);
                }
            }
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

        public void Dispose()
        {
            WriteSyncLog($"ClientStop lastTick={LastExecutedTick} verifiedChecks={VerifiedHashChecks} desyncs={DesyncCount} serverDesync={ServerReportedDesync}");
            _transport.Stop(true);
            try { _tickCsv?.Flush(); _tickCsv?.Dispose(); } catch { }
            try { _syncLog?.Flush(); _syncLog?.Dispose(); } catch { }
        }
    }
}
