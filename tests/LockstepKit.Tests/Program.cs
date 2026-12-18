using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using LiteNetLib;
using LockstepKit.Core;
using LockstepKit.Core.Snapshot;
using LockstepKit.Protocol;
using LockstepKit.Protocol.Messages;
using LockstepKit.Protocol.Server;
using LockstepKit.Protocol.Transport;
using LockstepKit.Replay;
using LockstepKit.Simulation;
using LockstepKit.Simulation.Commands;
using LockstepKit.Simulation.Deterministic;
using LockstepKit.Simulation.Network;

namespace LockstepKit.Tests
{
    internal static class Program
    {
        private static int _passed;
        private static int _failed;

        private static int Main()
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            KitLog.SuppressDefaultConsole = true;

            Console.WriteLine("================================================");
            Console.WriteLine(" LockstepKit Headless Verification Suite (.NET) ");
            Console.WriteLine("================================================");

            Run("1. Deterministic Math & Hash", TestDeterministicMathAndHash);
            Run("2. DeterministicRandom & Snapshot", TestDeterministicRandom);
            Run("3. Command Serialization (All 18 Generic RTS Commands)", TestCommandSerialization);
            Run("4. SnapshotWriter/Reader, Shared Lists & Coverage Audit", TestSnapshotAndCoverage);
            Run("5. SnapshotDelta & ReplaySnapshotFile Round-Trip", TestSnapshotDeltaAndFile);
            Run("6. JoinToken HMAC-SHA256 Security", TestJoinToken);
            Run("7. Live 2-Client Lockstep over ServerRoom + Replay Desync 0", TestTwoClientLockstepAndReplay);

            Console.WriteLine("------------------------------------------------");
            Console.WriteLine($"결과: {_passed} 통과 / {_failed} 실패");
            return _failed == 0 ? 0 : 1;
        }

        private static void Run(string name, Action test)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                test();
                _passed++;
                Console.WriteLine($"[PASS] {name} ({sw.ElapsedMilliseconds}ms)");
            }
            catch (Exception ex)
            {
                _failed++;
                Console.WriteLine($"[FAIL] {name}: {ex.Message}");
                Console.WriteLine(ex.StackTrace);
            }
        }

        private static void Assert(bool cond, string message)
        {
            if (!cond) throw new Exception("Assertion failed: " + message);
        }

        private static void TestDeterministicMathAndHash()
        {
            var a = new Int2(3, 4);
            var b = new Int2(6, 8);
            Assert(SimulationMath.GridDistanceSquared(a, b) == 25, "GridDistanceSquared");
            Assert(SimulationMath.ManhattanDistance(a, b) == 7, "ManhattanDistance");
            Assert(SimulationMath.ChebyshevDistance(a, b) == 4, "ChebyshevDistance");
            Assert(SimulationMath.IsInRangeSquared(a, b, 25), "IsInRangeSquared true");
            Assert(!SimulationMath.IsInRangeSquared(a, b, 24), "IsInRangeSquared false");

            var nearest = SimulationMath.NearestPointOnRect(new Int2(10, 2), new Int2(0, 0), new Int2(3, 3));
            Assert(nearest == new Int2(3, 2), "NearestPointOnRect");

            uint h1 = DeterministicHash.HashString("LockstepKit");
            uint h2 = DeterministicHash.HashString("LockstepKit");
            uint h3 = DeterministicHash.HashString("LockstepKit2");
            Assert(h1 == h2 && h1 != h3, "DeterministicHash FNV-1a stability");
        }

        private static void TestDeterministicRandom()
        {
            var r1 = new DeterministicRandom(123456789u);
            var r2 = new DeterministicRandom(123456789u);
            for (int i = 0; i < 500; i++)
                Assert(r1.Range(-1000, 1000) == r2.Range(-1000, 1000), "RNG sequence mismatch");

            var w = new SnapshotWriter(1024);
            r1.WriteSnapshot(w);

            var r3 = new DeterministicRandom(123456789u);
            r3.ReadSnapshot(new SnapshotReader(w.Buffer, w.Length));
            Assert(r1.State == r3.State, "RNG snapshot state mismatch");
            for (int i = 0; i < 100; i++)
                Assert(r1.Next(10000) == r3.Next(10000), "RNG post-snapshot mismatch");

            // 다른 초기 시드의 스냅샷 복원은 거부해야 함
            bool rejected = false;
            try { new DeterministicRandom(999u).ReadSnapshot(new SnapshotReader(w.Buffer, w.Length)); }
            catch (InvalidOperationException) { rejected = true; }
            Assert(rejected, "Mismatched initial seed snapshot should be rejected");
        }

        private static void TestCommandSerialization()
        {
            CommandSerializer.WarmupFormatters();

            var list = new List<GameCommand>
            {
                new MoveCommand { PlayerId = 1, UnitIds = new[] { 1, 2 }, TargetX = 5000, TargetZ = -3000, IsQueued = true },
                new StopCommand { PlayerId = 1, UnitIds = new[] { 1 } },
                new AttackCommand { PlayerId = 1, UnitIds = new[] { 2 }, TargetEntityId = 99 },
                new AttackMoveCommand { PlayerId = 1, UnitIds = new[] { 3 }, TargetX = 1200, TargetZ = 3400 },
                new PatrolCommand { PlayerId = 1, UnitIds = new[] { 4 }, TargetX = 100, TargetZ = 200 },
                new HoldPositionCommand { PlayerId = 1, UnitIds = new[] { 5 } },
                new BuildCommand { PlayerId = 1, UnitIds = new[] { 6 }, BuildingTypeId = 3, GridX = 10, GridY = 12 },
                new CancelBuildCommand { PlayerId = 1, BuildingId = 50 },
                new TrainCommand { PlayerId = 1, BuildingId = 50, UnitTypeId = 2 },
                new CancelTrainCommand { PlayerId = 1, BuildingId = 50, QueueIndex = 0 },
                new GatherCommand { PlayerId = 1, UnitIds = new[] { 6 }, ResourceNodeId = 77 },
                new ReturnResourceCommand { PlayerId = 1, UnitIds = new[] { 6 }, DropoffBuildingId = 50 },
                new StartResearchCommand { PlayerId = 1, BuildingId = 50, ResearchId = 9 },
                new CancelResearchCommand { PlayerId = 1, BuildingId = 50, ResearchId = 9 },
                new SetRallyCommand { PlayerId = 1, BuildingId = 50, TargetX = 2000, TargetZ = 2000 },
                new DestroyBuildingCommand { PlayerId = 1, BuildingId = 50 },
                new UseAbilityCommand { PlayerId = 1, UnitIds = new[] { 7 }, AbilityId = 4, TargetEntityId = 88, TargetX = 10, TargetZ = 20 },
                new CustomCommand { PlayerId = 1, UnitIds = new[] { 8 }, SubType = 42, Payload = new byte[] { 1, 2, 3, 4 } },
            };

            byte[] bytes = CommandSerializer.Serialize(list);
            Assert(bytes.Length > 0, "Serialized bytes empty");
            var restored = CommandSerializer.Deserialize(bytes);
            Assert(restored.Count == list.Count, $"Expected {list.Count} commands, got {restored.Count}");

            for (int i = 0; i < list.Count; i++)
                Assert(restored[i].Type == list[i].Type, $"Command {i} type mismatch");

            var custom = (CustomCommand)restored[17];
            Assert(custom.SubType == 42 && custom.Payload.Length == 4 && custom.Payload[3] == 4, "CustomCommand payload mismatch");
        }

        private sealed class AuditSample
        {
            public int Value = 0;
            [SnapshotSkip("진단 전용")]
            public string IgnoredNote = null;
        }

        private static void TestSnapshotAndCoverage()
        {
            var sharedPath = new List<Int2> { new Int2(1, 2), new Int2(3, 4) };
            var dict = new Dictionary<Int2, int> { [new Int2(5, 1)] = 10, [new Int2(2, 9)] = 20 };

            var w = new SnapshotWriter(4096);
            w.Audit = new Dictionary<Type, HashSet<string>>();
            w.Begin(typeof(AuditSample));
            w.Int(nameof(AuditSample.Value), 777);
            w.End();

            string auditResult = SnapshotCoverage.Check(w.Audit);
            Assert(auditResult == null, "Expected clean SnapshotCoverage, got: " + auditResult);

            w.Audit = null;
            w.Reset();
            w.Int("a", 42);
            w.Long("b", 1234567890123L);
            w.Str("s", "한글테스트");
            w.ListVec2I("p1", sharedPath);
            w.ListVec2I("p2", sharedPath); // 같은 리스트 참조 공유
            w.DictVec2IInt("d", dict);

            var r = new SnapshotReader(w.Buffer, w.Length);
            Assert(r.Int() == 42, "Int");
            Assert(r.Long() == 1234567890123L, "Long");
            Assert(r.Str() == "한글테스트", "Str UTF-8");
            var rp1 = r.ListVec2I(null);
            var rp2 = r.ListVec2I(null);
            Assert(ReferenceEquals(rp1, rp2), "Shared list reference identity must be preserved");
            Assert(rp1.Count == 2 && rp1[1] == new Int2(3, 4), "ListVec2I content");
            var rdict = new Dictionary<Int2, int>();
            r.DictVec2IIntInto(rdict);
            Assert(rdict[new Int2(5, 1)] == 10 && rdict[new Int2(2, 9)] == 20, "DictVec2IInt content");
            Assert(r.AtEnd, "Reader should be at end");
        }

        private static void TestSnapshotDeltaAndFile()
        {
            var world = new SimulationWorld();
            var units = new MiniUnitSystem(world.Random);
            world.RegisterSystem(units);
            world.Reset(42u);
            units.SpawnUnit(1, 0, 0, 100);
            units.SpawnUnit(2, 5000, 5000, 100);

            var sw = new SnapshotWriter(16 * 1024);
            var enc = new SnapshotDelta();
            var dec = new SnapshotDelta();

            string tmpReplay = Path.Combine(Path.GetTempPath(), $"lk_test_{Guid.NewGuid():N}.lkrep");
            string tmpSnap = tmpReplay + ".tmp";
            File.WriteAllBytes(tmpReplay, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }); // dummy replay body

            var snapshots = new List<(int tick, byte[] full)>();
            try
            {
                var fileWriter = new ReplaySnapshotFile.Writer(tmpSnap, 1700000000L, 42, 20);

                for (int step = 0; step < 3; step++)
                {
                    if (step == 1) units.IssueMove(1, new[] { 1 }, 3000, 1000);
                    if (step == 2) units.SpawnUnit(1, 1000, 2000, 100);
                    for (int t = 0; t < 20; t++) world.UpdateTick(step * 20 + t);

                    var segs = new List<SnapshotDelta.Seg>();
                    sw.Reset();
                    string curKey = null;
                    int curStart = 0;
                    sw.SegmentSink = (k, pos) =>
                    {
                        if (curKey != null) segs.Add(new SnapshotDelta.Seg { Key = curKey, Start = curStart, Len = pos - curStart });
                        curKey = k; curStart = pos;
                    };
                    world.WriteSnapshot(sw);
                    if (curKey != null) segs.Add(new SnapshotDelta.Seg { Key = curKey, Start = curStart, Len = sw.Length - curStart });
                    sw.SegmentSink = null;

                    byte[] fullCopy = new byte[sw.Length];
                    Buffer.BlockCopy(sw.Buffer, 0, fullCopy, 0, sw.Length);
                    snapshots.Add(((step + 1) * 20, fullCopy));

                    byte[] deltaBuf = enc.Encode(fullCopy, segs, out int deltaLen);
                    byte[] deltaCopy = new byte[deltaLen];
                    Buffer.BlockCopy(deltaBuf, 0, deltaCopy, 0, deltaLen);
                    enc.SetPrev(fullCopy, fullCopy.Length, segs);

                    fileWriter.Enqueue((step + 1) * 20, deltaCopy, deltaCopy.Length);
                }

                long blockSize = fileWriter.Finish(tmpReplay);
                Assert(blockSize > 0 && fileWriter.Error == null, "ReplaySnapshotFile.Finish failed: " + fileWriter.Error);

                byte[] whole = File.ReadAllBytes(tmpReplay);
                Assert(ReplaySnapshotFile.ReplayLength(whole) == 8, "Replay body length before snapshot footer");

                var reader = ReplaySnapshotFile.Reader.OpenForReplay(tmpReplay, out string err);
                Assert(reader != null && err == null, "OpenForReplay failed: " + err);
                Assert(reader.Entries.Count == 3, $"Expected 3 entries, got {reader.Entries.Count}");

                for (int i = 0; i < 3; i++)
                {
                    byte[] rebuilt = reader.Build(i, out int rebuiltLen, out string buildErr);
                    Assert(buildErr == null, "Build failed: " + buildErr);
                    byte[] expected = snapshots[i].full;
                    Assert(rebuiltLen == expected.Length, $"Entry {i} length mismatch");
                    for (int b = 0; b < expected.Length; b++)
                        Assert(rebuilt[b] == expected[b], $"Entry {i} byte mismatch at {b}");
                }
            }
            finally
            {
                try { File.Delete(tmpReplay); } catch { }
                try { File.Delete(tmpSnap); } catch { }
            }
        }

        private static void TestJoinToken()
        {
            byte[] secret = JoinToken.NewSecret();
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            string token = JoinToken.Create(secret, "room-1", "acct-1001", now + 60);

            Assert(JoinToken.Verify(secret, "room-1", token, now, out string acct) == JoinToken.Result.Ok && acct == "acct-1001", "Valid token");
            Assert(JoinToken.Verify(secret, "room-2", token, now, out _) == JoinToken.Result.WrongRoom, "WrongRoom");
            Assert(JoinToken.Verify(JoinToken.NewSecret(), "room-1", token, now, out _) == JoinToken.Result.BadSignature, "BadSignature");
            Assert(JoinToken.Verify(secret, "room-1", token, now + 60 + JoinToken.ClockSkewSec + 1, out _) == JoinToken.Result.Expired, "Expired");
            Assert(JoinToken.Verify(secret, "room-1", "broken", now, out _) == JoinToken.Result.Malformed, "Malformed");
        }

        /// <summary>
        /// 실제 LiteNetLib 소켓 + ServerRoom(데디 중계 서버) 위에서 2개의 헤드리스 RTS 클라이언트가
        /// 로비 입장 → 게임 시작 → 120틱(6초) 커맨드 실행 → 매 틱 상태 해시 완전 일치(Desync 0) 및
        /// 리플레이 녹화/오프라인 재생까지 동일 해시를 내는지 검증합니다.
        /// </summary>
        private static void TestTwoClientLockstepAndReplay()
        {
            const int port = 17911;
            const int totalTicks = 120;

            var hub = new InMemoryTransportHub();
            ITransport serverTransport = hub.CreateEndpoint();
            var room = new ServerRoom(serverTransport, new ServerRoomConfig { GameVersion = BuildVersion.Dev });
            Assert(serverTransport.StartServer(port), "Failed to start ServerRoom on virtual port " + port);

            var c1 = new HeadlessClient("Player1", hub.CreateEndpoint(), recordReplay: true);
            var c2 = new HeadlessClient("Player2", hub.CreateEndpoint(), recordReplay: false);

            try
            {
                Assert(c1.Connect("127.0.0.1", port), "Client 1 connect failed");
                Assert(c2.Connect("127.0.0.1", port), "Client 2 connect failed");

                // 1) 로비 입장 대기
                PumpUntil(() => c1.PlayerId > 0 && c2.PlayerId > 0 && c1.IsRoomMaster, 5000, serverTransport, room, c1, c2);
                Assert(c1.PlayerId == 1 && c2.PlayerId == 2, $"Unexpected IDs: c1={c1.PlayerId}, c2={c2.PlayerId}");

                // 2) 준비 및 방장 게임 시작 요청
                c2.SendReady(true);
                PumpUntil(() => c1.KnownPlayerCount == 2 && c1.IsPlayerReady(c2.PlayerId), 3000, serverTransport, room, c1, c2);
                c1.SendStartGameRequest(new[] { c1.PlayerId, c2.PlayerId });

                // 3) 양쪽 클라이언트 GameStart 수신 대기
                PumpUntil(() => c1.GameStarted && c2.GameStarted, 5000, serverTransport, room, c1, c2);
                Assert(c1.StartMsg.RandomSeed == c2.StartMsg.RandomSeed && c1.StartMsg.RandomSeed != 0, "Server-authoritative seed mismatch");

                // 4) 120틱 동안 다양한 RTS 커맨드 발행하며 락스텝 진행
                var sw = Stopwatch.StartNew();
                while ((c1.LastExecutedTick < totalTicks || c2.LastExecutedTick < totalTicks) && sw.ElapsedMilliseconds < 15000)
                {
                    serverTransport.Poll();
                    room.Update();

                    c1.Step(0.05f, tick =>
                    {
                        if (tick == 5) c1.Collector.AddMoveCommand(4000, 2000);
                        if (tick == 20) c1.Collector.AddCommand(new TrainCommand { BuildingId = 1, UnitTypeId = 1 });
                        if (tick == 40) c1.Collector.AddAttackCommand(2);
                        if (tick == 60) c1.Collector.AddCustomCommand(1, Array.Empty<byte>());
                    });
                    c2.Step(0.05f, tick =>
                    {
                        if (tick == 10) c2.Collector.AddMoveCommand(6000, 3000);
                        if (tick == 30) c2.Collector.AddCommand(new TrainCommand { BuildingId = 2, UnitTypeId = 2 });
                        if (tick == 50) c2.Collector.AddAttackCommand(1);
                    });

                    Thread.Sleep(2);
                }

                Assert(c1.LastExecutedTick >= totalTicks && c2.LastExecutedTick >= totalTicks,
                    $"Lockstep did not reach tick {totalTicks}: c1={c1.LastExecutedTick}, c2={c2.LastExecutedTick}");

                // 5) 매 틱 상태 해시 전수 비교 (Desync 0)
                for (int t = 0; t <= totalTicks; t++)
                {
                    Assert(c1.TickHashes.TryGetValue(t, out uint h1), $"c1 missing hash at tick {t}");
                    Assert(c2.TickHashes.TryGetValue(t, out uint h2), $"c2 missing hash at tick {t}");
                    Assert(h1 == h2, $"DESYNC at tick {t}: c1=0x{h1:X8} vs c2=0x{h2:X8}\nC1: {c1.World.BuildDesyncReport(t)}\nC2: {c2.World.BuildDesyncReport(t)}");
                }

                // 6) 리플레이 직렬화 → 오프라인 재생 → 최종 해시 일치 검증
                c1.Recorder.StopRecording(totalTicks);
                ReplayData replayData = c1.Recorder.BuildData();
                byte[] replayBytes = ReplaySerializer.Serialize(replayData);
                Assert(replayBytes.Length > 0, "Replay serialized bytes empty");

                ReplayData loaded = ReplaySerializer.Deserialize(replayBytes);
                var player = new ReplayPlayerCore();
                Assert(player.Load(loaded), "ReplayPlayerCore.Load failed");

                var replayWorld = new SimulationWorld();
                var replayUnits = new MiniUnitSystem(replayWorld.Random);
                replayWorld.RegisterSystem(replayUnits);
                replayWorld.Reset(loaded.Start.RandomSeed);
                replayUnits.SpawnUnit(1, 0, 0, 100);
                replayUnits.SpawnUnit(2, 10_000, 0, 100);

                var replayExec = new CommandExecutorCore();
                replayExec.RegisterHandler(new MiniMoveHandler(replayUnits));
                replayExec.RegisterHandler(new MiniAttackHandler(replayUnits));
                replayExec.RegisterHandler(new MiniTrainHandler(replayUnits));
                replayExec.RegisterHandler(new MiniCustomHandler(replayUnits));

                for (int t = 0; t <= totalTicks; t++)
                {
                    var inputs = player.GetHumanInputsForTick(t);
                    var sortedPids = new List<int>(inputs.Keys);
                    sortedPids.Sort();
                    for (int i = 0; i < sortedPids.Count; i++)
                    {
                        int pid = sortedPids[i];
                        replayExec.ExecuteCommands(t, pid, inputs[pid]);
                    }
                    replayWorld.UpdateTick(t);

                    uint rh = replayWorld.ComputeStateHash();
                    Assert(rh == c1.TickHashes[t], $"Replay divergence at tick {t}: replay=0x{rh:X8} vs live=0x{c1.TickHashes[t]:X8}");
                    if (player.TryGetExpectedHash(t, out uint expectedHash))
                        Assert(rh == expectedHash, $"Replay checkpoint hash mismatch at tick {t}");
                }
            }
            finally
            {
                c1.Stop();
                c2.Stop();
                serverTransport.Stop(false);
            }
        }

        private static void PumpUntil(Func<bool> cond, int timeoutMs, ITransport serverTransport, ServerRoom room, HeadlessClient c1, HeadlessClient c2)
        {
            var sw = Stopwatch.StartNew();
            while (!cond() && sw.ElapsedMilliseconds < timeoutMs)
            {
                serverTransport.Poll();
                room.Update();
                c1.PollOnly();
                c2.PollOnly();
                Thread.Sleep(5);
            }
            Assert(cond(), $"Condition timed out after {timeoutMs}ms");
        }

        private sealed class HeadlessClient
        {
            private readonly string _name;
            private readonly ITransport _transport;
            private readonly MessageHandlerCore _msgHandler = new MessageHandlerCore();
            private readonly LockstepManagerCore _lockstep = new LockstepManagerCore(inputDelay: 3, maxWaitTicks: 100, timeoutSeconds: 5f);
            private readonly LockstepRunnerCore _runner = new LockstepRunnerCore();
            private readonly CommandExecutorCore _executor = new CommandExecutorCore();
            private readonly MiniUnitSystem _units;
            private readonly HashSet<int> _scheduledTicks = new HashSet<int>();

            public readonly SimulationWorld World = new SimulationWorld();
            public readonly CommandCollectorCore Collector = new CommandCollectorCore();
            public readonly ReplayRecorderCore Recorder;
            public readonly Dictionary<int, uint> TickHashes = new Dictionary<int, uint>();

            public int PlayerId { get; private set; }
            public bool IsRoomMaster { get; private set; }
            public int KnownPlayerCount { get; private set; }
            private readonly HashSet<int> _readyPlayers = new HashSet<int>();
            public bool IsPlayerReady(int pid) => _readyPlayers.Contains(pid);
            public bool GameStarted { get; private set; }
            public GameStartMessage StartMsg { get; private set; }
            public int LastExecutedTick { get; private set; } = -1;

            public HeadlessClient(string name, ITransport transport, bool recordReplay)
            {
                _name = name;
                _transport = transport;
                if (recordReplay) Recorder = new ReplayRecorderCore();

                _units = new MiniUnitSystem(World.Random);
                World.RegisterSystem(_units);
                _executor.RegisterHandler(new MiniMoveHandler(_units));
                _executor.RegisterHandler(new MiniAttackHandler(_units));
                _executor.RegisterHandler(new MiniTrainHandler(_units));
                _executor.RegisterHandler(new MiniCustomHandler(_units));

                _transport.PeerConnected += _ => SendJoin();
                _transport.DataReceived += (peerId, reader) => _msgHandler.HandleMessage(peerId, reader);

                _msgHandler.RegisterHandler(MessageType.JoinResponse, (_, r) =>
                {
                    var res = MessageSerializer.ReadData<JoinResponseMessage>(r);
                    if (res.Accepted)
                    {
                        PlayerId = res.PlayerId;
                        Collector.SetLocalPlayerId(PlayerId);
                        Collector.SetSelectedUnits(new[] { PlayerId }); // 자신의 초기 유닛 선택
                    }
                });

                _msgHandler.RegisterHandler(MessageType.PlayerList, (_, r) =>
                {
                    var list = MessageSerializer.ReadData<PlayerListMessage>(r);
                    KnownPlayerCount = list.Players?.Length ?? 0;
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

                // Lockstep 배선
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
                    TickHashes[tick] = hash;
                    Recorder?.RecordHash(tick, hash, null);
                    LastExecutedTick = tick;
                };
                _lockstep.OnInputRequired += tick => _runner.HandleInputRequired(tick);
            }

            public bool Connect(string host, int port) => _transport.Connect(host, port);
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
                        RandomSeed = 0, // 서버가 권위 시드 생성
                        StartTick = 0,
                        TickRate = (int)SimulationConst.TickRate,
                        InputDelay = 3,
                        MapName = "TestArena",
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
                _units.SpawnUnit(1, 0, 0, 100);
                _units.SpawnUnit(2, 10_000, 0, 100);

                var drivers = new List<int>(msg.RosterPlayerIds);
                Recorder?.StartRecording(msg, msg.MapName, BuildVersion.Current, "test-fp", 1700000000L, drivers);

                _runner.StartGame();
                _lockstep.StartLockstep(msg.InputDelay, msg.StartTick, drivers);
                for (int t = msg.StartTick; t <= msg.StartTick + msg.InputDelay; t++)
                    _lockstep.SubmitInputForTick(t, Array.Empty<byte>());
                GameStarted = true;
            }

            private float _elapsed;

            public void Step(float deltaTime, Action<int> scheduleInputForTick)
            {
                _transport.Poll();
                if (!GameStarted) return;

                _elapsed += deltaTime;
                int inputTick = _lockstep.InputTick;
                if (_scheduledTicks.Add(inputTick))
                    scheduleInputForTick?.Invoke(inputTick);

                _lockstep.Tick(deltaTime, _elapsed);
            }
        }
    }
}
