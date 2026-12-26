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
using LockstepKit.Simulation.Navigation;
using LockstepKit.Simulation.Network;

namespace LockstepKit.Tests
{
    internal static class Program
    {
        private static int _passed;
        private static int _failed;

        private static int Main(string[] args)
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            KitLog.SuppressDefaultConsole = true;

            if (args != null && args.Length > 0 && args[0] == "--relay-e2e")
            {
                string httpUrl = args.Length > 1 ? args[1] : "http://127.0.0.1:17700";
                int rounds = args.Length > 2 && int.TryParse(args[2], out int r) ? Math.Max(1, r) : 5;
                int ticks = args.Length > 3 && int.TryParse(args[3], out int t) ? Math.Max(10, t) : 100;
                return RunLiveRelayE2E(httpUrl, rounds, ticks);
            }
            if (args != null && args.Length > 0 && args[0] == "--replay-bench")
            {
                return RunReplayStripAndRebuildBenchmark();
            }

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
            Run("8. Multi-Room Relay (Single UDP Port, 2 Concurrent Rooms, Chat & Lockstep Isolation)", TestMultiRoomRelay);
            Run("9. Binary NetworkMessages (23 Types), ReplayHeader & Corrupt Payload Guard", TestBinaryProtocolAndReplayCodec);
            Run("10. Replay Snapshot Strip, Rebuild & Seek Desync 0", TestReplayStripAndRebuild);
            Run("11. ReplaySeekIndexManager Async Background Rebuild & Cache Hit", TestAsyncBackgroundSeekRebuild);
            Run("12. DeterministicMath (ISqrt/Sin/Cos/Atan2) & Integer ORCA Avoidance", TestDeterministicMathAndOrca);
            Run("13. Reconnect, Late-Join Observer & Graded Desync Snapshot Recovery", TestReconnectLateJoinAndDesyncRecovery);

            Console.WriteLine("------------------------------------------------");
            Console.WriteLine($"寃곌낵: {_passed} ?듦낵 / {_failed} ?ㅽ뙣");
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

            // Mismatched initial seed snapshot should be rejected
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

        private static void TestBinaryProtocolAndReplayCodec()
        {
            var gs = new GameStartMessage
            {
                RandomSeed = 123u, StartTick = 0, TickRate = 20, InputDelay = 2,
                MapName = "Hunters", SpeedMultiplier = 1, GameSettingsData = new byte[] { 9, 8 },
                RosterPlayerIds = new[] { 1, 2 }, RosterFactions = new[] { 0, 1 },
                RosterIsAI = new[] { 0, 1 }, RosterAiDifficulty = new[] { 0, 2 },
                RosterTeamIds = new[] { 1, 2 }, RosterSlotIndex = new[] { 0, 1 },
                RosterColorIndices = new[] { 0, 1 }, RosterSeatIndex = new[] { 1, 2 },
            };
            var pi = new PlayerInfo
            {
                PlayerId = 1, PlayerName = "Kim", IsReady = true, IsHost = true, TeamId = 1,
                Faction = 2, IsObserver = false, IsNonPlayer = false, AiDifficulty = 3,
                ColorIndex = 4, SeatSlot = 1, SpawnPick = 5
            };

            Assert(MessageSerializer.Deserialize<JoinRequestMessage>(MessageSerializer.Serialize(new JoinRequestMessage { PlayerName = "P1", Version = "1.0", Password = "pw", ProtocolVersion = 7, JoinToken = "tok" })).JoinToken == "tok", "JoinRequestMessage");
            Assert(MessageSerializer.Deserialize<JoinResponseMessage>(MessageSerializer.Serialize(new JoinResponseMessage { Accepted = true, PlayerId = 2, RejectReason = "", RejectCode = 0, IsDedicatedServer = true })).IsDedicatedServer, "JoinResponseMessage");
            Assert(MessageSerializer.Deserialize<PlayerInfo>(MessageSerializer.Serialize(pi)).SpawnPick == 5, "PlayerInfo");
            Assert(MessageSerializer.Deserialize<PlayerListMessage>(MessageSerializer.Serialize(new PlayerListMessage { Players = new[] { pi }, GameSpeed = 2, StageId = "S1" })).Players[0].PlayerName == "Kim", "PlayerListMessage");
            Assert(MessageSerializer.Deserialize<RoomSettingsRequestMessage>(MessageSerializer.Serialize(new RoomSettingsRequestMessage { StageId = "H8", GameSpeed = 1, MapSlotCount = 8, ColorCount = 8, SeatControls = new[] { 1, 2 }, SeatTeams = new[] { 1, 2 } })).SeatTeams[1] == 2, "RoomSettingsRequestMessage");
            Assert(MessageSerializer.Deserialize<LobbySlotEditRequestMessage>(MessageSerializer.Serialize(new LobbySlotEditRequestMessage { Op = 2, TargetPlayerId = 3, Value = 4, Name = "AI" })).Name == "AI", "LobbySlotEditRequestMessage");
            Assert(MessageSerializer.Deserialize<AISlotRequestMessage>(MessageSerializer.Serialize(new AISlotRequestMessage { Faction = 1, TeamId = 2, Difficulty = 3, PlayerName = "Bot", SeatSlot = 4 })).PlayerName == "Bot", "AISlotRequestMessage");
            Assert(MessageSerializer.Deserialize<PlayerLeftMessage>(MessageSerializer.Serialize(new PlayerLeftMessage { PlayerId = 5, WasObserver = true })).WasObserver, "PlayerLeftMessage");
            Assert(MessageSerializer.Deserialize<PlayerReadyMessage>(MessageSerializer.Serialize(new PlayerReadyMessage { PlayerId = 1, IsReady = true })).IsReady, "PlayerReadyMessage");
            Assert(MessageSerializer.Deserialize<PlayerUpdateMessage>(MessageSerializer.Serialize(new PlayerUpdateMessage { Player = pi })).Player.ColorIndex == 4, "PlayerUpdateMessage");
            Assert(MessageSerializer.Deserialize<ChatMessage>(MessageSerializer.Serialize(new ChatMessage { PlayerId = 1, Message = "?덈뀞", Scope = 2, TargetPlayerId = 3 })).Message == "?덈뀞", "ChatMessage");
            Assert(MessageSerializer.Deserialize<GameStartMessage>(MessageSerializer.Serialize(gs)).MapName == "Hunters", "GameStartMessage");
            Assert(MessageSerializer.Deserialize<StartGameRequestMessage>(MessageSerializer.Serialize(new StartGameRequestMessage { Start = gs })).Start.RandomSeed == 123u, "StartGameRequestMessage");
            Assert(MessageSerializer.Deserialize<SceneReadyMessage>(MessageSerializer.Serialize(new SceneReadyMessage { PlayerId = 9 })).PlayerId == 9, "SceneReadyMessage");
            Assert(MessageSerializer.Deserialize<GameSettingsMessage>(MessageSerializer.Serialize(new GameSettingsMessage { MapName = "M", MaxPlayers = 8, GameSpeed = 2 })).MaxPlayers == 8, "GameSettingsMessage");
            Assert(MessageSerializer.Deserialize<TickInputMessage>(MessageSerializer.Serialize(new TickInputMessage { Tick = 50, PlayerId = 2, CommandData = new byte[] { 1, 2, 3 } })).CommandData.Length == 3, "TickInputMessage");
            Assert(MessageSerializer.Deserialize<TickInputAckMessage>(MessageSerializer.Serialize(new TickInputAckMessage { Tick = 50, PlayerId = 2 })).Tick == 50, "TickInputAckMessage");
            Assert(MessageSerializer.Deserialize<TickSyncMessage>(MessageSerializer.Serialize(new TickSyncMessage { CurrentTick = 100, ServerTime = 99999L })).ServerTime == 99999L, "TickSyncMessage");
            Assert(MessageSerializer.Deserialize<StateHashMessage>(MessageSerializer.Serialize(new StateHashMessage { Tick = 20, PlayerId = 1, Hash = 0xDEADBEEFu })).Hash == 0xDEADBEEFu, "StateHashMessage");
            Assert(MessageSerializer.Deserialize<DesyncDetectedMessage>(MessageSerializer.Serialize(new DesyncDetectedMessage { Tick = 20, MismatchedPlayers = new[] { 1, 2 } })).MismatchedPlayers.Length == 2, "DesyncDetectedMessage");
            Assert(MessageSerializer.Deserialize<DesyncStateReportMessage>(MessageSerializer.Serialize(new DesyncStateReportMessage { Tick = 20, PlayerId = 1, FinalHash = 7u, DetailedState = "detail" })).DetailedState == "detail", "DesyncStateReportMessage");
            Assert(MessageSerializer.Deserialize<PingMessage>(MessageSerializer.Serialize(new PingMessage { Timestamp = 123456L })).Timestamp == 123456L, "PingMessage");
            Assert(MessageSerializer.Deserialize<PongMessage>(MessageSerializer.Serialize(new PongMessage { OriginalTimestamp = 10L, ServerTimestamp = 20L })).ServerTimestamp == 20L, "PongMessage");

            var rep = new ReplayData
            {
                FormatVersion = ReplayConst.FORMAT_VERSION,
                BuildId = "b1", DataFingerprint = "fp", StageId = "Hunters8P", RecordedAtUnixSec = 1700000000L,
                Start = gs, FinalTick = 1234, Invalidated = false, InputDriverPlayerIds = new[] { 1, 2 },
                NamePlayerIds = new[] { 1, 2 }, PlayerNames = new[] { "A", "B" }, RecorderCode = "RC",
                PlayerCodes = new[] { "C1", "C2" }, ReplayVersion = ReplayConst.REPLAY_VERSION,
                SimCodeHash = "SCH", DataSnapshotFormat = 1, GameEnded = true,
                HumanInputs = new[] { new ReplayTickData { Tick = 10, Inputs = new[] { new ReplayPlayerInput { PlayerId = 1, CommandData = new byte[] { 5, 6 } } } } },
                AIInputs = new[] { new ReplayTickData { Tick = 15, Inputs = new[] { new ReplayPlayerInput { PlayerId = 2, CommandData = new byte[] { 7 } } } } },
                Hashes = new[]
                {
                    new ReplayHashCheckpoint
                    {
                        Tick = 20, StateHash = 0x12345678u,
                        Probe = new ReplayProbe
                        {
                            RandomState = 77u, HeroHash = 17, EnvHash = 9u, UnitCount = 10,
                            Food = new[] { 100, 200 }, Wood = new[] { 50, 60 },
                            UnitIds = new[] { 1 }, UnitHashes = new[] { 0xAAu },
                            BuildingIds = new[] { 2 }, BuildingHashes = new[] { 0xBBu },
                            UnitDetails = new[] { new ReplayUnitDetail { Id = 1, Hp = 100, GridSetSource = 8 } },
                            NodeInaccessibleCount = 3, NodeInaccessibleSum = 999L,
                        }
                    }
                },
                TraceFileName = "trace.bin",
                DataSnapshot = new byte[] { 1, 2, 3, 4, 5 },
            };

            byte[] repBytes = ReplaySerializer.Serialize(rep);
            var hdr = ReplaySerializer.DeserializeHeader(repBytes);
            Assert(hdr != null && hdr.StageId == "Hunters8P" && hdr.FinalTick == 1234 && hdr.GameEnded && hdr.PlayerNames[1] == "B", "ReplayHeader roundtrip");
            var full = ReplaySerializer.Deserialize(repBytes);
            Assert(full != null && full.Hashes[0].Probe.UnitDetails[0].GridSetSource == 8 && full.DataSnapshot.Length == 5, "ReplayData full roundtrip");

            Assert(ReplaySerializer.Deserialize(new byte[] { 0, 1, 2, 3 }) == null, "Corrupt replay rejected");
            Assert(ReplaySerializer.DeserializeHeader(new byte[] { 76, 75, 82, 80, 1, 0x7F, 0x7F, 0x7F, 0x7F }) == null, "Malformed replay header rejected");
            bool threw = false;
            try { MessageSerializer.Deserialize<JoinRequestMessage>(new byte[] { 0, 0xFF, 0xFF, 0xFF, 0x7F }); }
            catch (InvalidDataException) { threw = true; }
            Assert(threw, "Malicious huge length rejected cleanly");
        }

        private sealed class AuditSample
        {
            public int Value = 0;
            [SnapshotSkip("吏꾨떒 ?꾩슜")]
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
        /// ?ㅼ젣 LiteNetLib ?뚯폆 + ServerRoom(?곕뵒 以묎퀎 ?쒕쾭) ?꾩뿉??2媛쒖쓽 ?ㅻ뱶由ъ뒪 RTS ?대씪?댁뼵?멸?
        /// 濡쒕퉬 ?낆옣 ??寃뚯엫 ?쒖옉 ??120??6珥? 而ㅻ㎤???ㅽ뻾 ??留????곹깭 ?댁떆 ?꾩쟾 ?쇱튂(Desync 0) 諛?        /// 由ы뵆?덉씠 ?뱁솕/?ㅽ봽?쇱씤 ?ъ깮源뚯? ?숈씪 ?댁떆瑜??대뒗吏 寃利앺빀?덈떎.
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

                PumpUntil(() => c1.PlayerId > 0 && c2.PlayerId > 0 && c1.IsRoomMaster, 5000, serverTransport, room, c1, c2);
                Assert(c1.PlayerId == 1 && c2.PlayerId == 2, $"Unexpected IDs: c1={c1.PlayerId}, c2={c2.PlayerId}");

                // 2) 以鍮?諛?諛⑹옣 寃뚯엫 ?쒖옉 ?붿껌
                c2.SendReady(true);
                PumpUntil(() => c1.KnownPlayerCount == 2 && c1.IsPlayerReady(c2.PlayerId), 3000, serverTransport, room, c1, c2);
                c1.SendStartGameRequest(new[] { c1.PlayerId, c2.PlayerId });

                PumpUntil(() => c1.GameStarted && c2.GameStarted, 5000, serverTransport, room, c1, c2);
                Assert(c1.StartMsg.RandomSeed == c2.StartMsg.RandomSeed && c1.StartMsg.RandomSeed != 0, "Server-authoritative seed mismatch");

                // 4) 120???숈븞 ?ㅼ뼇??RTS 而ㅻ㎤??諛쒗뻾?섎ŉ ?쎌뒪??吏꾪뻾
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

                // 5) 留????곹깭 ?댁떆 ?꾩닔 鍮꾧탳 (Desync 0)
                for (int t = 0; t <= totalTicks; t++)
                {
                    Assert(c1.TickHashes.TryGetValue(t, out uint h1), $"c1 missing hash at tick {t}");
                    Assert(c2.TickHashes.TryGetValue(t, out uint h2), $"c2 missing hash at tick {t}");
                    Assert(h1 == h2, $"DESYNC at tick {t}: c1=0x{h1:X8} vs c2=0x{h2:X8}\nC1: {c1.World.BuildDesyncReport(t)}\nC2: {c2.World.BuildDesyncReport(t)}");
                }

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

        private static void TestMultiRoomRelay()
        {
            int port = 19880 + (Environment.TickCount & 0xFF);
            var serverTransport = new LiteNetLibTransport(new TransportConfig { MaxConnections = 16 });
            Assert(serverTransport.StartServer(port), $"Multi-room relay server failed to start on port {port}");

            using var router = new MultiRoomRouter(serverTransport, new MultiRoomRouterConfig
            {
                MaxRooms = 10,
                EmptyLobbyExitSec = 5,
                NoJoinExitSec = 30,
            });

            // ?⑥씪 UDP ?ы듃??諛?A, 諛?B ?숈떆 ?앹꽦
            var roomAHost = router.CreateRoom("acct-a1", BuildVersion.Dev, roomName: "RoomA", isPublic: true);
            var roomBHost = router.CreateRoom("acct-b1", BuildVersion.Dev, roomName: "RoomB", isPublic: true);
            Assert(roomAHost.Ok && roomBHost.Ok && roomAHost.RoomId != roomBHost.RoomId, "Both rooms should be created with distinct IDs");

            var roomAGuest = router.IssueJoinToken(roomAHost.RoomId, "acct-a2");
            var roomBGuest = router.IssueJoinToken(roomBHost.RoomId, "acct-b2");
            Assert(roomAGuest.Ok && roomBGuest.Ok, "Guest join tokens should be issued");

            // 怨듦컻 諛?紐⑸줉 ?뺤씤
            var pubRooms = router.ListPublicRooms();
            Assert(pubRooms.Length == 2, $"Expected 2 public rooms, got {pubRooms.Length}");

            var a1 = new HeadlessClient("A1", new LiteNetLibTransport(new TransportConfig()), false, roomAHost.Token);
            var a2 = new HeadlessClient("A2", new LiteNetLibTransport(new TransportConfig()), false, roomAGuest.Token);
            var b1 = new HeadlessClient("B1", new LiteNetLibTransport(new TransportConfig()), false, roomBHost.Token);
            var b2 = new HeadlessClient("B2", new LiteNetLibTransport(new TransportConfig()), false, roomBGuest.Token);
            var bad = new HeadlessClient("Bad", new LiteNetLibTransport(new TransportConfig()), false, "forged.token");

            try
            {
                Assert(a1.Connect("127.0.0.1", port), "A1 connect");
                Assert(a2.Connect("127.0.0.1", port), "A2 connect");
                Assert(b1.Connect("127.0.0.1", port), "B1 connect");
                Assert(b2.Connect("127.0.0.1", port), "B2 connect");
                Assert(bad.Connect("127.0.0.1", port), "Bad connect");

                WaitRouter(router, new[] { a1, a2, b1, b2, bad },
                    () => a1.PlayerId > 0 && a2.PlayerId > 0 && b1.PlayerId > 0 && b2.PlayerId > 0 && bad.JoinRejected,
                    4000);

                Assert(bad.JoinRejected && bad.PlayerId == 0, "Forged token must be rejected");
                WaitRouter(router, new[] { a1, a2, b1, b2 },
                    () => a1.KnownPlayerCount == 2 && a2.KnownPlayerCount == 2 && b1.KnownPlayerCount == 2 && b2.KnownPlayerCount == 2,
                    3000);

                a1.SendChat("Hello Room A", ChatScope.All);
                b1.SendChat("Hello Room B", ChatScope.All);
                WaitRouter(router, new[] { a1, a2, b1, b2 },
                    () => a2.ReceivedChats.Count >= 1 && b2.ReceivedChats.Count >= 1,
                    3000);

                Assert(a2.ReceivedChats.Exists(m => m.Message == "Hello Room A"), "A2 should receive Room A chat");
                Assert(!a2.ReceivedChats.Exists(m => m.Message == "Hello Room B"), "A2 must NOT receive Room B chat");
                Assert(b2.ReceivedChats.Exists(m => m.Message == "Hello Room B"), "B2 should receive Room B chat");
                Assert(!b2.ReceivedChats.Exists(m => m.Message == "Hello Room A"), "B2 must NOT receive Room A chat");

                // ??諛??숈떆??寃뚯엫 ?쒖옉 諛??쎌뒪??40??吏꾪뻾
                WaitRouter(router, new[] { a1, a2, b1, b2 },
                    () => (a1.IsRoomMaster || a2.IsRoomMaster) && (b1.IsRoomMaster || b2.IsRoomMaster),
                    3000);
                var aHost = a1.IsRoomMaster ? a1 : a2;
                var aGuest = a1.IsRoomMaster ? a2 : a1;
                var bHost = b1.IsRoomMaster ? b1 : b2;
                var bGuest = b1.IsRoomMaster ? b2 : b1;

                aGuest.SendReady(true);
                bGuest.SendReady(true);
                WaitRouter(router, new[] { a1, a2, b1, b2 },
                    () => aHost.IsPlayerReady(aGuest.PlayerId) && bHost.IsPlayerReady(bGuest.PlayerId),
                    3000);

                var aRoster = new[] { a1.PlayerId, a2.PlayerId };
                Array.Sort(aRoster);
                var bRoster = new[] { b1.PlayerId, b2.PlayerId };
                Array.Sort(bRoster);
                aHost.SendStartGameRequest(aRoster);
                bHost.SendStartGameRequest(bRoster);
                WaitRouter(router, new[] { a1, a2, b1, b2 },
                    () => a1.GameStarted && a2.GameStarted && b1.GameStarted && b2.GameStarted,
                    3000);

                const int targetTick = 40;
                var sw = Stopwatch.StartNew();
                while ((a1.LastExecutedTick < targetTick || a2.LastExecutedTick < targetTick ||
                        b1.LastExecutedTick < targetTick || b2.LastExecutedTick < targetTick) &&
                       sw.ElapsedMilliseconds < 8000)
                {
                    router.PollAndUpdate();
                    a1.Step(0.05f, t => { if (t == 5) a1.Collector.AddMoveCommand(1000, 2000); });
                    a2.Step(0.05f, t => { if (t == 8) a2.Collector.AddMoveCommand(5000, 1000); });
                    b1.Step(0.05f, t => { if (t == 6) b1.Collector.AddMoveCommand(3000, 4000); });
                    b2.Step(0.05f, t => { if (t == 9) b2.Collector.AddMoveCommand(7000, 2000); });
                    Thread.Sleep(4);
                }

                Assert(a1.LastExecutedTick >= targetTick && a2.LastExecutedTick >= targetTick, "Room A ticks completed");
                Assert(b1.LastExecutedTick >= targetTick && b2.LastExecutedTick >= targetTick, "Room B ticks completed");

                for (int t = 0; t <= targetTick; t++)
                {
                    Assert(a1.TickHashes[t] == a2.TickHashes[t], $"Room A Desync at tick {t}");
                    Assert(b1.TickHashes[t] == b2.TickHashes[t], $"Room B Desync at tick {t}");
                }

                a1.Stop();
                a2.Stop();
                WaitRouter(router, new[] { b1, b2 }, () => router.RoomCount == 1, 5000);
                Assert(router.RoomCount == 1, $"Room A should be auto-removed while Room B remains (count={router.RoomCount})");
            }
            finally
            {
                a1.Stop();
                a2.Stop();
                b1.Stop();
                b2.Stop();
                bad.Stop();
                serverTransport.Stop(false);
            }
        }

        private static void WaitRouter(MultiRoomRouter router, HeadlessClient[] clients, Func<bool> cond, int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            while (!cond() && sw.ElapsedMilliseconds < timeoutMs)
            {
                router.PollAndUpdate();
                for (int i = 0; i < clients.Length; i++) clients[i].PollOnly();
                Thread.Sleep(5);
            }
            Assert(cond(), $"MultiRoomRouter condition timed out after {timeoutMs}ms");
        }

        private static void WaitClients(HeadlessClient[] clients, Func<bool> cond, int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            while (!cond() && sw.ElapsedMilliseconds < timeoutMs)
            {
                for (int i = 0; i < clients.Length; i++) clients[i].PollOnly();
                Thread.Sleep(5);
            }
            Assert(cond(), $"Live RelayServer condition timed out after {timeoutMs}ms");
        }

        private static int RunLiveRelayE2E(string httpUrl, int rounds, int targetTicks)
        {
            Console.WriteLine("============================================================");
            Console.WriteLine($" Live RelayServer E2E Sync Test ({rounds} rounds x 2 rooms x {targetTicks} ticks)");
            Console.WriteLine($" Server HTTP: {httpUrl}");
            Console.WriteLine("============================================================");

            using var api = new RelayRoomClient(httpUrl);
            int totalMatches = 0;
            int totalDesyncs = 0;

            for (int round = 1; round <= rounds; round++)
            {
                var sw = Stopwatch.StartNew();
                var rAHost = api.CreateRoomAsync($"dev:r{round}_a1", BuildVersion.Dev, "", $"Round{round}-A", true).GetAwaiter().GetResult();
                var rBHost = api.CreateRoomAsync($"dev:r{round}_b1", BuildVersion.Dev, "", $"Round{round}-B", true).GetAwaiter().GetResult();
                Assert(rAHost.Ok && rBHost.Ok, $"Round {round}: CreateRoom failed ({rAHost.Error} / {rBHost.Error})");

                var rAGuest = api.JoinRoomAsync(rAHost.RoomId, $"dev:r{round}_a2").GetAwaiter().GetResult();
                var rBGuest = api.JoinRoomAsync(rBHost.RoomId, $"dev:r{round}_b2").GetAwaiter().GetResult();
                Assert(rAGuest.Ok && rBGuest.Ok, $"Round {round}: JoinRoom failed ({rAGuest.Error} / {rBGuest.Error})");

                var pub = api.ListPublicRoomsAsync().GetAwaiter().GetResult();
                Assert(pub.Length >= 2, $"Round {round}: Expected >=2 public rooms, got {pub.Length}");

                var a1 = new HeadlessClient($"R{round}_A1", new LiteNetLibTransport(new TransportConfig()), false, rAHost.Token);
                var a2 = new HeadlessClient($"R{round}_A2", new LiteNetLibTransport(new TransportConfig()), false, rAGuest.Token);
                var b1 = new HeadlessClient($"R{round}_B1", new LiteNetLibTransport(new TransportConfig()), false, rBHost.Token);
                var b2 = new HeadlessClient($"R{round}_B2", new LiteNetLibTransport(new TransportConfig()), false, rBGuest.Token);
                var all = new[] { a1, a2, b1, b2 };

                try
                {
                    Assert(a1.Connect(rAHost.Host, rAHost.Port), "A1 connect");
                    Assert(a2.Connect(rAGuest.Host, rAGuest.Port), "A2 connect");
                    Assert(b1.Connect(rBHost.Host, rBHost.Port), "B1 connect");
                    Assert(b2.Connect(rBGuest.Host, rBGuest.Port), "B2 connect");

                    WaitClients(all, () => a1.PlayerId > 0 && a2.PlayerId > 0 && b1.PlayerId > 0 && b2.PlayerId > 0, 5000);
                    WaitClients(all, () => (a1.IsRoomMaster || a2.IsRoomMaster) && (b1.IsRoomMaster || b2.IsRoomMaster), 3000);
                    WaitClients(all, () => a1.KnownPlayerCount == 2 && a2.KnownPlayerCount == 2 && b1.KnownPlayerCount == 2 && b2.KnownPlayerCount == 2, 3000);

                    // ?멸쾶??濡쒕퉬 梨꾪똿 諛?寃⑸━ ?뺤씤
                    a1.SendChat($"R{round} RoomA Ping", ChatScope.All);
                    b1.SendChat($"R{round} RoomB Ping", ChatScope.All);
                    WaitClients(all, () => a2.ReceivedChats.Count >= 1 && b2.ReceivedChats.Count >= 1, 3000);
                    Assert(a2.ReceivedChats.Exists(m => m.Message == $"R{round} RoomA Ping") && !a2.ReceivedChats.Exists(m => m.Message == $"R{round} RoomB Ping"), "RoomA chat isolation");
                    Assert(b2.ReceivedChats.Exists(m => m.Message == $"R{round} RoomB Ping") && !b2.ReceivedChats.Exists(m => m.Message == $"R{round} RoomA Ping"), "RoomB chat isolation");

                    var aHost = a1.IsRoomMaster ? a1 : a2;
                    var aGuest = a1.IsRoomMaster ? a2 : a1;
                    var bHost = b1.IsRoomMaster ? b1 : b2;
                    var bGuest = b1.IsRoomMaster ? b2 : b1;

                    aGuest.SendReady(true);
                    bGuest.SendReady(true);
                    WaitClients(all, () => aHost.IsPlayerReady(aGuest.PlayerId) && bHost.IsPlayerReady(bGuest.PlayerId), 3000);

                    var aRoster = new[] { a1.PlayerId, a2.PlayerId };
                    Array.Sort(aRoster);
                    var bRoster = new[] { b1.PlayerId, b2.PlayerId };
                    Array.Sort(bRoster);

                    aHost.SendStartGameRequest(aRoster);
                    bHost.SendStartGameRequest(bRoster);
                    WaitClients(all, () => a1.GameStarted && a2.GameStarted && b1.GameStarted && b2.GameStarted, 4000);

                    var simWatch = Stopwatch.StartNew();
                    while ((a1.LastExecutedTick < targetTicks || a2.LastExecutedTick < targetTicks ||
                            b1.LastExecutedTick < targetTicks || b2.LastExecutedTick < targetTicks) &&
                           simWatch.ElapsedMilliseconds < 15000)
                    {
                        a1.Step(0.05f, t =>
                        {
                            if (t == 5) a1.Collector.AddMoveCommand(2000 + round * 100, 1500);
                            if (t == 25) a1.Collector.AddCommand(new TrainCommand { BuildingId = 1, UnitTypeId = 1 });
                            if (t == 50) a1.Collector.AddAttackCommand(2);
                            if (t == 75) a1.Collector.AddCustomCommand(1, Array.Empty<byte>());
                        });
                        a2.Step(0.05f, t =>
                        {
                            if (t == 10) a2.Collector.AddMoveCommand(6000, 2500 + round * 50);
                            if (t == 35) a2.Collector.AddCommand(new TrainCommand { BuildingId = 2, UnitTypeId = 2 });
                            if (t == 60) a2.Collector.AddAttackCommand(1);
                        });
                        b1.Step(0.05f, t =>
                        {
                            if (t == 6) b1.Collector.AddMoveCommand(3500, 4000 - round * 80);
                            if (t == 30) b1.Collector.AddCommand(new TrainCommand { BuildingId = 1, UnitTypeId = 2 });
                            if (t == 55) b1.Collector.AddAttackCommand(2);
                        });
                        b2.Step(0.05f, t =>
                        {
                            if (t == 12) b2.Collector.AddMoveCommand(7000, 3000);
                            if (t == 40) b2.Collector.AddCustomCommand(1, Array.Empty<byte>());
                            if (t == 65) b2.Collector.AddAttackCommand(1);
                        });
                        Thread.Sleep(3);
                    }

                    Assert(a1.LastExecutedTick >= targetTicks && a2.LastExecutedTick >= targetTicks, $"Round {round} RoomA ticks incomplete");
                    Assert(b1.LastExecutedTick >= targetTicks && b2.LastExecutedTick >= targetTicks, $"Round {round} RoomB ticks incomplete");

                    int roundDesync = 0;
                    for (int t = 0; t <= targetTicks; t++)
                    {
                        if (a1.TickHashes[t] != a2.TickHashes[t]) roundDesync++;
                        if (b1.TickHashes[t] != b2.TickHashes[t]) roundDesync++;
                    }
                    totalDesyncs += roundDesync;
                    totalMatches += 2;

                    Console.WriteLine(
                        $"[Round {round}/{rounds}] PASS ({sw.ElapsedMilliseconds}ms) | " +
                        $"RoomA({rAHost.RoomId}) final=0x{a1.TickHashes[targetTicks]:X8} | " +
                        $"RoomB({rBHost.RoomId}) final=0x{b1.TickHashes[targetTicks]:X8} | " +
                        $"Desync={roundDesync}");
                    Assert(roundDesync == 0, $"Round {round} detected {roundDesync} desync ticks!");
                }
                finally
                {
                    a1.Stop();
                    a2.Stop();
                    b1.Stop();
                    b2.Stop();
                }

                Thread.Sleep(150);
            }

            Console.WriteLine("------------------------------------------------------------");
            Console.WriteLine($"珥?{totalMatches}留ㅼ튂 ({rounds}?쇱슫??횞 2諛?횞 {targetTicks}?? ?꾨즺 ???꾩쟻 Desync: {totalDesyncs}");
            return totalDesyncs == 0 ? 0 : 1;
        }

        private static void TestReplayStripAndRebuild()
        {
            var r = RunSingleReplayStripBench(totalTicks: 600, initialUnits: 20, intervalTicks: 100);
            Assert(r.StrippedBytes < r.FullBytes, $"Stripped ({r.StrippedBytes}B) should be smaller than full ({r.FullBytes}B)");
            Assert(r.SeekDesyncs == 0, $"Seek desync detected: {r.SeekDesyncs}");
        }

        private static void TestAsyncBackgroundSeekRebuild()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "lockstepkit_bg_seek_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(tempDir);
            string replayPath = Path.Combine(tempDir, "shared_stripped.lkrep");

            try
            {
                const int totalTicks = 600;
                const int initialUnits = 20;
                const int intervalTicks = 100;
                const uint seed = 0xCAFE1234u;

                var startMsg = new GameStartMessage
                {
                    RandomSeed = seed, StartTick = 0, TickRate = 20, InputDelay = 3,
                    MapName = "BgSeekArena", SpeedMultiplier = 1,
                    RosterPlayerIds = new[] { 1, 2 }, RosterFactions = new[] { 0, 0 },
                    RosterIsAI = new[] { 0, 0 }, RosterAiDifficulty = new[] { 0, 0 },
                    RosterTeamIds = new[] { 0, 1 }, RosterColorIndices = new[] { 0, 1 },
                };

                var world = new SimulationWorld();
                var units = new MiniUnitSystem(world.Random);
                world.RegisterSystem(units);
                world.Reset(seed);
                SpawnBenchUnits(units, initialUnits);
                var exec = CreateBenchExecutor(units);
                var c1 = new CommandCollectorCore(); c1.SetLocalPlayerId(1); c1.SetSelectedUnits(new[] { 1, 3 });
                var c2 = new CommandCollectorCore(); c2.SetLocalPlayerId(2); c2.SetSelectedUnits(new[] { 2, 4 });
                var rec = new ReplayRecorderCore();
                rec.StartRecording(startMsg, startMsg.MapName, BuildVersion.Dev, "bg-fp", 1700000000L, new List<int> { 1, 2 });
                var dict = new Dictionary<int, byte[]>(2);
                uint expectedFinal = 0;

                for (int t = 0; t <= totalTicks; t++)
                {
                    if (t % 25 == 5) c1.AddMoveCommand(1500 + t, 2000);
                    if (t % 30 == 10) c2.AddMoveCommand(7000 - t, 3000);
                    byte[] b1 = c1.FlushCommands(), b2 = c2.FlushCommands();
                    dict[1] = b1; dict[2] = b2;
                    rec.RecordHumanTick(t, dict);
                    exec.ExecuteCommands(t, 1, b1);
                    exec.ExecuteCommands(t, 2, b2);
                    world.UpdateTick(t);
                    if (t == totalTicks) expectedFinal = world.ComputeStateHash();
                }
                rec.StopRecording(totalTicks);
                File.WriteAllBytes(replayPath, ReplaySerializer.Serialize(rec.BuildData()));
                Assert(!ReplaySnapshotFile.HasSnapshotBlock(replayPath), "Shared replay should have no tail");

                using var mgr = new ReplaySeekIndexManager();
                var readyEvt = new ManualResetEventSlim(false);
                mgr.SeekReady += _ => readyEvt.Set();

                SimulationWorld bgWorld = null;
                MiniUnitSystem bgUnits = null;
                CommandExecutorCore bgExec = null;
                var bgPids = new List<int>(4);

                Assert(mgr.AttachOrRebuildAsync(
                    replayPath,
                    intervalTicks,
                    initWorld: data =>
                    {
                        bgWorld = new SimulationWorld();
                        bgUnits = new MiniUnitSystem(bgWorld.Random);
                        bgWorld.RegisterSystem(bgUnits);
                        bgWorld.Reset(data.Start.RandomSeed);
                        SpawnBenchUnits(bgUnits, initialUnits);
                        bgExec = CreateBenchExecutor(bgUnits);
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
                    writeSnapshot: sw => bgWorld.WriteSnapshot(sw)), "AttachOrRebuildAsync started");

                Assert(readyEvt.Wait(5000), "Background seek rebuild should complete within 5s");
                Assert(mgr.IsSeekReady && mgr.State == SeekIndexState.Ready && mgr.Progress >= 0.99f, "SeekIndexManager ready");

                // 諛깃렇?쇱슫???앹꽦 寃곌낵濡?50% 吏??Seek ???앷퉴吏 ?ъ깮 ???댁떆 ?쇱튂 ?뺤씤
                Assert(mgr.TryBuildSnapshotForTick(totalTicks / 2, out byte[] snapBuf, out int snapLen, out int snapTick, out string err), $"TryBuildSnapshotForTick: {err}");
                var repData = ReplaySerializer.Deserialize(File.ReadAllBytes(replayPath));
                var sp = new ReplayPlayerCore(); sp.Load(repData);
                var sworld = new SimulationWorld();
                var sunits = new MiniUnitSystem(sworld.Random);
                sworld.RegisterSystem(sunits);
                sworld.Reset(repData.Start.RandomSeed);
                sworld.ReadSnapshot(new SnapshotReader(snapBuf, snapLen));
                var sexec = CreateBenchExecutor(sunits);
                for (int t = snapTick + 1; t <= totalTicks; t++)
                {
                    var inputs = sp.GetHumanInputsForTick(t);
                    bgPids.Clear();
                    foreach (int pid in inputs.Keys) bgPids.Add(pid);
                    bgPids.Sort();
                    for (int i = 0; i < bgPids.Count; i++)
                        sexec.ExecuteCommands(t, bgPids[i], inputs[bgPids[i]]);
                    sworld.UpdateTick(t);
                }
                Assert(sworld.ComputeStateHash() == expectedFinal, "Background-rebuilt seek hash mismatch");

                // 2?뚯감 ?대엺 ??.lksnap 罹먯떆 利됱떆 ?덊듃 ?뺤씤 (諛깃렇?쇱슫???ъ떎???놁씠 利됱떆 Ready)
                using var mgr2 = new ReplaySeekIndexManager();
                bool bgRan = false;
                Assert(mgr2.AttachOrRebuildAsync(replayPath, intervalTicks, _ => bgRan = true, (_, __) => { }, _ => { }), "Cache attach");
                Assert(mgr2.IsSeekReady && !bgRan, "Second open should hit .lksnap cache immediately without rebuilding");
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }
        }

        private static void TestDeterministicMathAndOrca()
        {
            Assert(DeterministicMath.ISqrt(0) == 0 && DeterministicMath.ISqrt(1) == 1 && DeterministicMath.ISqrt(1000000L) == 1000L, "ISqrt");
            Assert(DeterministicMath.Sin(0) == 0 && DeterministicMath.Cos(0) == 1024, "Sin/Cos 0");
            Assert(DeterministicMath.Sin(256) == 1024 && DeterministicMath.Cos(256) == 0, "Sin/Cos 90");
            Assert(DeterministicMath.Sin(512) == 0 && DeterministicMath.Cos(512) == -1024, "Sin/Cos 180");
            Assert(DeterministicMath.Sin(768) == -1024 && DeterministicMath.Cos(768) == 0, "Sin/Cos 270");
            Assert(DeterministicMath.Sin(128) == 724 && DeterministicMath.Cos(128) == 724, "Sin/Cos 45");
            Assert(DeterministicMath.Atan2(0, 100) == 0 && DeterministicMath.Atan2(100, 0) == 256, "Atan2 axes");
            Assert(Math.Abs(DeterministicMath.Atan2(1000, 1000) - 128) <= 1, "Atan2 45 deg");
            DeterministicMath.Rotate(1000, 0, 256, out long rx, out long ry);
            Assert(rx == 0 && ry == 1000, $"Rotate 90 deg: ({rx},{ry})");
            Assert(DeterministicMath.ShortestAngleDelta(1020, 4) == 8, "ShortestAngleDelta wrap");

            // 2) DeterministicOrca verification
            var orca1 = new DeterministicOrca { TimeHorizonTicks = 16 };
            var orca2 = new DeterministicOrca { TimeHorizonTicks = 16 };
            var a = new OrcaAgent { Id = 1, X = 0, Y = 0, Vx = 250, Vy = 0, PrefVx = 250, PrefVy = 0, Radius = 450, MaxSpeed = 300 };
            var b = new OrcaAgent { Id = 2, X = 2000, Y = 10, Vx = -250, Vy = 0, PrefVx = -250, PrefVy = 0, Radius = 450, MaxSpeed = 300 };
            var listA = new List<OrcaAgent> { b };
            var listB = new List<OrcaAgent> { a };

            orca1.ComputeVelocity(a, listA, out int avx1, out int avy1);
            orca1.ComputeVelocity(b, listB, out int bvx1, out int bvy1);
            orca2.ComputeVelocity(a, listA, out int avx2, out int avy2);
            orca2.ComputeVelocity(b, listB, out int bvx2, out int bvy2);

            Assert(avx1 == avx2 && avy1 == avy2 && bvx1 == bvx2 && bvy1 == bvy2, "ORCA must be bit-deterministic");
            Assert(avy1 != 0 || bvy1 != 0, "Head-on ORCA agents should deflect laterally to avoid collision");
            Assert(DeterministicMath.Length(avx1, avy1) <= a.MaxSpeed + 1, "ORCA velocity clamped to MaxSpeed");
        }

        private static void TestReconnectLateJoinAndDesyncRecovery()
        {
            // 1) SnapshotChunkTransfer + Out-of-order Reassembly
            var raw = new byte[4500];
            var rng = new DeterministicRandom(987654u);
            for (int i = 0; i < raw.Length; i++) raw[i] = (byte)rng.Next(256);
            var chunks = SnapshotChunkTransfer.Split(transferId: 1, targetPlayerId: 3, snapshotTick: 42, raw, raw.Length, compress: true, chunkBytes: 600);
            Assert(chunks.Length >= 2, $"Expected multiple chunks, got {chunks.Length}");

            var reasm = new SnapshotChunkReassembler();
            bool done = false;
            int outTick = -1;
            byte[] restored = null;
            for (int i = chunks.Length - 1; i >= 0; i--) // ??닚 ?섏떊
            {
                if (reasm.AddChunk(chunks[i], out outTick, out restored)) done = true;
            }
            Assert(done && outTick == 42 && restored != null && restored.Length == raw.Length, "Out-of-order chunk reassembly");
            for (int i = 0; i < raw.Length; i++) Assert(restored[i] == raw[i], $"Chunk byte mismatch at {i}");

            // 2) DesyncRecoveryLadder ?곹깭 ?꾩씠
            var ladder = new DesyncRecoveryLadder { MaxRecoveryAttempts = 2, CooldownTicks = 100 };
            Assert(ladder.Evaluate(2, 50) == DesyncRecoveryLadder.Decision.RequestSnapshotRecovery, "Ladder 1st");
            Assert(ladder.Evaluate(2, 80) == DesyncRecoveryLadder.Decision.CooldownSkip, "Ladder cooldown");
            Assert(ladder.Evaluate(2, 200) == DesyncRecoveryLadder.Decision.RequestSnapshotRecovery, "Ladder 2nd");
            Assert(ladder.Evaluate(2, 400) == DesyncRecoveryLadder.Decision.EscalateTerminal, "Ladder terminal");

            // 3) Live ServerRoom ?듯빀: 以묐룄 愿???ㅻ깄???섏떊 + Desync 媛먯? ???먮룞 ?ㅻ깄??蹂듦뎄
            var hub = new InMemoryTransportHub();
            ITransport serverT = hub.CreateEndpoint();
            var room = new ServerRoom(serverT, new ServerRoomConfig
            {
                GameVersion = BuildVersion.Dev,
                AllowInGameLateJoin = true,
                EnableGradedDesyncRecovery = true,
            });
            Assert(serverT.StartServer(18890), "StartServer 18890");

            var hostT = hub.CreateEndpoint();
            var guestT = hub.CreateEndpoint();
            var obsT = hub.CreateEndpoint();

            var hostWorld = new SimulationWorld();
            var hostUnits = new MiniUnitSystem(hostWorld.Random);
            hostWorld.RegisterSystem(hostUnits);

            var guestWorld = new SimulationWorld();
            var guestUnits = new MiniUnitSystem(guestWorld.Random);
            guestWorld.RegisterSystem(guestUnits);

            var obsWorld = new SimulationWorld();
            var obsUnits = new MiniUnitSystem(obsWorld.Random);
            obsWorld.RegisterSystem(obsUnits);

            int hostPid = 0, guestPid = 0, obsPid = 0;
            bool gameStarted = false;
            int transferSeq = 1;
            int snapReqCount = 0;
            int ackReceivedByHost = 0;
            var guestReasm = new SnapshotChunkReassembler();
            var obsReasm = new SnapshotChunkReassembler();
            bool obsSynced = false;
            bool guestRecovered = false;
            int currentTick = 20;

            void WireJoin(ITransport t, string name)
            {
                t.PeerConnected += _ =>
                {
                    var w = t.GetWriter();
                    MessageSerializer.WriteMessage(w, MessageType.JoinRequest, new JoinRequestMessage
                    {
                        PlayerName = name, Version = BuildVersion.Dev, Password = "", ProtocolVersion = NetworkConst.ProtocolVersion, JoinToken = ""
                    });
                    t.SendToFirstPeer(w, DeliveryMethod.ReliableOrdered);
                };
            }

            WireJoin(hostT, "Host");
            WireJoin(guestT, "Guest");
            WireJoin(obsT, "LateObserver");

            hostT.DataReceived += (_, r) =>
            {
                var type = MessageSerializer.ReadMessageType(r);
                if (type == MessageType.JoinResponse) hostPid = MessageSerializer.ReadData<JoinResponseMessage>(r).PlayerId;
                else if (type == MessageType.GameStart)
                {
                    var gs = MessageSerializer.ReadData<GameStartMessage>(r);
                    hostWorld.Reset(gs.RandomSeed);
                    hostUnits.SpawnUnit(1, 1000, 2000, 100);
                    hostUnits.SpawnUnit(2, 5000, 6000, 100);
                    for (int t = 0; t <= currentTick; t++) hostWorld.UpdateTick(t);
                    gameStarted = true;
                }
                else if (type == MessageType.SnapshotRequest)
                {
                    var req = MessageSerializer.ReadData<SnapshotRequestMessage>(r);
                    snapReqCount++;
                    var sw = new SnapshotWriter(8192);
                    hostWorld.WriteSnapshot(sw);
                    var split = SnapshotChunkTransfer.Split(transferSeq++, req.TargetPlayerId, currentTick, sw.Buffer, sw.Length);
                    for (int i = 0; i < split.Length; i++)
                    {
                        var w = hostT.GetWriter();
                        MessageSerializer.WriteMessage(w, MessageType.SnapshotChunk, split[i]);
                        hostT.SendToFirstPeer(w, DeliveryMethod.ReliableOrdered);
                    }
                }
                else if (type == MessageType.SnapshotAck)
                {
                    var ack = MessageSerializer.ReadData<SnapshotAckMessage>(r);
                    if (ack.Success) ackReceivedByHost++;
                }
            };

            guestT.DataReceived += (_, r) =>
            {
                var type = MessageSerializer.ReadMessageType(r);
                if (type == MessageType.JoinResponse) guestPid = MessageSerializer.ReadData<JoinResponseMessage>(r).PlayerId;
                else if (type == MessageType.GameStart)
                {
                    var gs = MessageSerializer.ReadData<GameStartMessage>(r);
                    guestWorld.Reset(gs.RandomSeed);
                    guestUnits.SpawnUnit(1, 1000, 2000, 100);
                    guestUnits.SpawnUnit(2, 5000, 6000, 100);
                    for (int t = 0; t <= currentTick; t++) guestWorld.UpdateTick(t);
                }
                else if (type == MessageType.SnapshotChunk)
                {
                    var chunk = MessageSerializer.ReadData<SnapshotChunkMessage>(r);
                    if (guestReasm.AddChunk(chunk, out int snapTick, out byte[] snapBytes))
                    {
                        guestWorld.ReadSnapshot(new SnapshotReader(snapBytes, snapBytes.Length));
                        guestRecovered = (guestWorld.ComputeStateHash() == hostWorld.ComputeStateHash());
                        var w = guestT.GetWriter();
                        MessageSerializer.WriteMessage(w, MessageType.SnapshotAck, new SnapshotAckMessage
                        {
                            TransferId = chunk.TransferId, TargetPlayerId = guestPid, RestoredTick = snapTick, Success = guestRecovered
                        });
                        guestT.SendToFirstPeer(w, DeliveryMethod.ReliableOrdered);
                    }
                }
            };

            obsT.DataReceived += (_, r) =>
            {
                var type = MessageSerializer.ReadMessageType(r);
                if (type == MessageType.JoinResponse) obsPid = MessageSerializer.ReadData<JoinResponseMessage>(r).PlayerId;
                else if (type == MessageType.GameStart)
                {
                    var gs = MessageSerializer.ReadData<GameStartMessage>(r);
                    obsWorld.Reset(gs.RandomSeed);
                }
                else if (type == MessageType.SnapshotChunk)
                {
                    var chunk = MessageSerializer.ReadData<SnapshotChunkMessage>(r);
                    if (obsReasm.AddChunk(chunk, out int snapTick, out byte[] snapBytes))
                    {
                        obsWorld.ReadSnapshot(new SnapshotReader(snapBytes, snapBytes.Length));
                        obsSynced = (obsWorld.ComputeStateHash() == hostWorld.ComputeStateHash());
                        var w = obsT.GetWriter();
                        MessageSerializer.WriteMessage(w, MessageType.SnapshotAck, new SnapshotAckMessage
                        {
                            TransferId = chunk.TransferId, TargetPlayerId = obsPid, RestoredTick = snapTick, Success = obsSynced
                        });
                        obsT.SendToFirstPeer(w, DeliveryMethod.ReliableOrdered);
                    }
                }
            };

            void Pump(int steps = 25)
            {
                for (int i = 0; i < steps; i++)
                {
                    serverT.Poll(); room.Update();
                    hostT.Poll(); guestT.Poll(); obsT.Poll();
                }
            }

            hostT.Connect("127.0.0.1", 18890);
            guestT.Connect("127.0.0.1", 18890);
            Pump();
            Assert(hostPid == 1 && guestPid == 2, "Host & guest joined");

            var readyW = guestT.GetWriter();
            MessageSerializer.WriteMessage(readyW, MessageType.PlayerReady, new PlayerReadyMessage { PlayerId = guestPid, IsReady = true });
            guestT.SendToFirstPeer(readyW, DeliveryMethod.ReliableOrdered);
            Pump();

            var startW = hostT.GetWriter();
            MessageSerializer.WriteMessage(startW, MessageType.StartGameRequest, new StartGameRequestMessage
            {
                Start = new GameStartMessage
                {
                    RandomSeed = 0, StartTick = 0, TickRate = 20, InputDelay = 3, MapName = "RecoveryArena", SpeedMultiplier = 1,
                    RosterPlayerIds = new[] { 1, 2 }, RosterFactions = new[] { 0, 0 }, RosterIsAI = new[] { 0, 0 },
                    RosterAiDifficulty = new[] { 0, 0 }, RosterTeamIds = new[] { 0, 1 }, RosterColorIndices = new[] { 0, 1 },
                }
            });
            hostT.SendToFirstPeer(startW, DeliveryMethod.ReliableOrdered);
            Pump();
            Assert(gameStarted, "Match started");

            // A) 以묐룄 愿??LateJoinObserver) ?낆옣 ???먮룞 ?ㅻ깄???섏떊 & ?댁떆 ?쇱튂
            obsT.Connect("127.0.0.1", 18890);
            Pump(40);
            Assert(obsPid > 0 && obsSynced, "Late-join observer should receive snapshot and match host hash");

            // B) Guest 媛뺤젣 Desync 二쇱엯 ??ServerRoom ?④퀎??蹂듦뎄 ?붿껌 ??Host ?ㅻ깄???꾩넚 ??Guest ?댁떆 蹂듦뎄
            guestUnits.SpawnUnit(2, 9999, 9999, 50); // ?몄쐞??Desync ?좊컻
            Assert(guestWorld.ComputeStateHash() != hostWorld.ComputeStateHash(), "Injected desync must diverge hash");

            var h1W = hostT.GetWriter();
            MessageSerializer.WriteMessage(h1W, MessageType.StateHash, new StateHashMessage { Tick = currentTick, PlayerId = hostPid, Hash = hostWorld.ComputeStateHash() });
            hostT.SendToFirstPeer(h1W, DeliveryMethod.ReliableOrdered);

            var h2W = guestT.GetWriter();
            MessageSerializer.WriteMessage(h2W, MessageType.StateHash, new StateHashMessage { Tick = currentTick, PlayerId = guestPid, Hash = guestWorld.ComputeStateHash() });
            guestT.SendToFirstPeer(h2W, DeliveryMethod.ReliableOrdered);

            var h3W = obsT.GetWriter();
            MessageSerializer.WriteMessage(h3W, MessageType.StateHash, new StateHashMessage { Tick = currentTick, PlayerId = obsPid, Hash = obsWorld.ComputeStateHash() });
            obsT.SendToFirstPeer(h3W, DeliveryMethod.ReliableOrdered);

            Pump(50);
            Assert(guestRecovered, "Desynced guest should recover exact host hash via SnapshotChunk");
            Assert(snapReqCount >= 2 && ackReceivedByHost >= 2, $"Expected >=2 snapshot transfers & acks (req={snapReqCount}, ack={ackReceivedByHost})");
        }

        private static int RunReplayStripAndRebuildBenchmark()
        {
            Console.WriteLine("========================================================================================================");
            Console.WriteLine(" Replay Snapshot Strip & Rebuild Benchmark (20Hz, Interval=600 ticks / 30s)");
            Console.WriteLine("========================================================================================================");
            Console.WriteLine($"{"시나리오",-18} | {"원본(KB)",9} | {"제거후(KB)",10} | {"절감률",7} | {"본문로드",8} | {"시뮬재생성",10} | {"스냅샷압축",10} | {"총재생성",9} | {"Desync",6}");
            Console.WriteLine(new string('-', 104));

            var scenarios = new[]
            {
                (Label: "10분 (12k틱/60유닛)", Ticks: 12000, Units: 60, Interval: 600),
                (Label: "20분 (24k틱/100유닛)", Ticks: 24000, Units: 100, Interval: 600),
                (Label: "40분 (48k틱/120유닛)", Ticks: 48000, Units: 120, Interval: 600),
            };

            int totalDesyncs = 0;
            foreach (var s in scenarios)
            {
                var r = RunSingleReplayStripBench(s.Ticks, s.Units, s.Interval);
                totalDesyncs += r.SeekDesyncs;
                double savedPct = r.FullBytes > 0 ? (1.0 - (double)r.StrippedBytes / r.FullBytes) * 100.0 : 0.0;
                Console.WriteLine(
                    $"{s.Label,-18} | {r.FullBytes / 1024.0,9:F1} | {r.StrippedBytes / 1024.0,10:F1} | {savedPct,6:F1}% | " +
                    $"{r.DeserializeMs,6}ms | {r.SimElapsedMs,8}ms | {r.SnapshotWriteMs,8}ms | {r.TotalRebuildMs,7}ms | {r.SeekDesyncs,6}");
            }

            Console.WriteLine(new string('-', 104));
            Console.WriteLine($"누적 구간 이동(Seek) Desync: {totalDesyncs}");
            return totalDesyncs == 0 ? 0 : 1;
        }

        private struct ReplayBenchStats
        {
            public long FullBytes;
            public long StrippedBytes;
            public long DeserializeMs;
            public long SimElapsedMs;
            public long SnapshotWriteMs;
            public long TotalRebuildMs;
            public int SeekDesyncs;
        }

        private static ReplayBenchStats RunSingleReplayStripBench(int totalTicks, int initialUnits, int intervalTicks)
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "lockstepkit_replay_bench_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(tempDir);
            string fullPath = Path.Combine(tempDir, "match_full.lkrep");
            string strippedPath = Path.Combine(tempDir, "match_stripped.lkrep");
            string snapTmp = Path.Combine(tempDir, "orig.snap.tmp");

            try
            {
                const uint seed = 0x51A7BEEFu;
                var startMsg = new GameStartMessage
                {
                    RandomSeed = seed,
                    StartTick = 0,
                    TickRate = 20,
                    InputDelay = 3,
                    MapName = "BenchArena",
                    SpeedMultiplier = 1,
                    RosterPlayerIds = new[] { 1, 2 },
                    RosterFactions = new[] { 0, 0 },
                    RosterIsAI = new[] { 0, 0 },
                    RosterAiDifficulty = new[] { 0, 0 },
                    RosterTeamIds = new[] { 0, 1 },
                    RosterColorIndices = new[] { 0, 1 },
                };

                // 1) ?먮낯 留ㅼ튂 ?ㅽ뻾 + 由ы뵆?덉씠 ?뱁솕 + ?ㅻ깄??瑗щ━ ?묒꽦
                var world = new SimulationWorld();
                var units = new MiniUnitSystem(world.Random);
                world.RegisterSystem(units);
                world.Reset(seed);
                SpawnBenchUnits(units, initialUnits);

                var exec = CreateBenchExecutor(units);
                var collector1 = new CommandCollectorCore();
                var collector2 = new CommandCollectorCore();
                collector1.SetLocalPlayerId(1);
                collector2.SetLocalPlayerId(2);
                collector1.SetSelectedUnits(new[] { 1, 3, 5 });
                collector2.SetSelectedUnits(new[] { 2, 4, 6 });

                var recorder = new ReplayRecorderCore();
                recorder.StartRecording(startMsg, startMsg.MapName, BuildVersion.Dev, "bench-fp", 1700000000L, new List<int> { 1, 2 });

                var snapWriter = new SnapshotWriter(64 * 1024);
                var delta = new SnapshotDelta();
                var segs = new List<SnapshotDelta.Seg>(1);
                var origSnapFile = new ReplaySnapshotFile.Writer(snapTmp, 1700000000L, unchecked((int)seed), intervalTicks);
                var tickInputs = new Dictionary<int, byte[]>(2);
                uint finalExpectedHash = 0;

                for (int t = 0; t <= totalTicks; t++)
                {
                    if (t % 20 == 5) collector1.AddMoveCommand(1000 + (t % 5000), 2000 + (t % 3000));
                    if (t % 35 == 10) collector2.AddMoveCommand(8000 - (t % 4000), 3000 + (t % 2000));
                    if (t % 120 == 20) collector1.AddAttackCommand(2);
                    if (t % 150 == 40) collector2.AddAttackCommand(1);

                    byte[] b1 = collector1.FlushCommands();
                    byte[] b2 = collector2.FlushCommands();
                    tickInputs[1] = b1;
                    tickInputs[2] = b2;
                    recorder.RecordHumanTick(t, tickInputs);

                    exec.ExecuteCommands(t, 1, b1);
                    exec.ExecuteCommands(t, 2, b2);
                    world.UpdateTick(t);

                    uint h = world.ComputeStateHash();
                    if (t % ReplayConst.HASH_CHECKPOINT_INTERVAL == 0 || t == totalTicks)
                        recorder.RecordHash(t, h, null);
                    if (t == totalTicks) finalExpectedHash = h;

                    if (t % intervalTicks == 0 || t == totalTicks)
                    {
                        snapWriter.Reset();
                        world.WriteSnapshot(snapWriter);
                        segs.Clear();
                        segs.Add(new SnapshotDelta.Seg { Key = "world", Start = 0, Len = snapWriter.Length });
                        byte[] enc = delta.Encode(snapWriter.Buffer, segs, out int dlen);
                        delta.SetPrev(snapWriter.Buffer, snapWriter.Length, segs);
                        byte[] copy = new byte[dlen];
                        Buffer.BlockCopy(enc, 0, copy, 0, dlen);
                        origSnapFile.Enqueue(t, copy, dlen);
                    }
                }

                recorder.StopRecording(totalTicks);
                byte[] bodyBytes = ReplaySerializer.Serialize(recorder.BuildData());
                File.WriteAllBytes(fullPath, bodyBytes);
                long appended = origSnapFile.Finish(fullPath);
                Assert(appended > 0, "Original snapshot tail append failed");

                long fullLen = new FileInfo(fullPath).Length;
                Assert(ReplaySnapshotFile.HasSnapshotBlock(fullPath), "Full replay must have snapshot block");

                // 2) ?ㅻ깄??瑗щ━ ?쒓굅 (怨듭쑀/寃쎈웾??
                long savedBytes = ReplaySnapshotFile.StripSnapshotBlockToFile(fullPath, strippedPath);
                long strippedLen = new FileInfo(strippedPath).Length;
                Assert(savedBytes > 0 && !ReplaySnapshotFile.HasSnapshotBlock(strippedPath), "Stripped replay must not have snapshot block");

                // 3) 瑗щ━ ?녿뒗 由ы뵆?덉씠?먯꽌 怨좎냽 由ъ떆裕щ젅?댁뀡?쇰줈 ?ㅻ깄??.lksnap) ?ъ깮??諛??쒓컙 怨꾩륫
                SimulationWorld rbWorld = null;
                MiniUnitSystem rbUnits = null;
                CommandExecutorCore rbExec = null;
                var sortedPids = new List<int>(4);

                var rebuild = ReplaySnapshotFile.RebuildForReplay(
                    strippedPath,
                    intervalTicks,
                    initWorld: data =>
                    {
                        rbWorld = new SimulationWorld();
                        rbUnits = new MiniUnitSystem(rbWorld.Random);
                        rbWorld.RegisterSystem(rbUnits);
                        rbWorld.Reset(data.Start.RandomSeed);
                        SpawnBenchUnits(rbUnits, initialUnits);
                        rbExec = CreateBenchExecutor(rbUnits);
                    },
                    stepTick: (t, player) =>
                    {
                        var inputs = player.GetHumanInputsForTick(t);
                        sortedPids.Clear();
                        foreach (int pid in inputs.Keys) sortedPids.Add(pid);
                        sortedPids.Sort();
                        for (int i = 0; i < sortedPids.Count; i++)
                            rbExec.ExecuteCommands(t, sortedPids[i], inputs[sortedPids[i]]);
                        rbWorld.UpdateTick(t);
                    },
                    writeSnapshot: sw => rbWorld.WriteSnapshot(sw),
                    appendToReplay: false);

                Assert(rebuild.Ok, $"RebuildForReplay failed: {rebuild.Error}");

                // 4) Verify seek with rebuilt .lksnap
                var reader = ReplaySnapshotFile.Reader.OpenForReplay(strippedPath, out string openErr);
                Assert(reader != null, $"OpenForReplay failed after rebuild: {openErr}");

                var replayData = ReplaySerializer.Deserialize(File.ReadAllBytes(strippedPath));
                var seekPlayer = new ReplayPlayerCore();
                Assert(seekPlayer.Load(replayData), "seekPlayer.Load");

                int desyncs = 0;
                int[] seekTargets = new[] { totalTicks / 2, (totalTicks * 4) / 5 };
                foreach (int target in seekTargets)
                {
                    int idx = reader.IndexFor(target);
                    Assert(idx >= 0, $"No snapshot index for tick {target}");
                    byte[] snapBuf = reader.Build(idx, out int snapLen, out string buildErr);
                    Assert(snapBuf != null, $"Snapshot build failed: {buildErr}");

                    var seekWorld = new SimulationWorld();
                    var seekUnits = new MiniUnitSystem(seekWorld.Random);
                    seekWorld.RegisterSystem(seekUnits);
                    seekWorld.Reset(replayData.Start.RandomSeed);
                    seekWorld.ReadSnapshot(new SnapshotReader(snapBuf, snapLen));
                    var seekExec = CreateBenchExecutor(seekUnits);

                    int resumeTick = reader.Entries[idx].Tick + 1;
                    for (int t = resumeTick; t <= totalTicks; t++)
                    {
                        var inputs = seekPlayer.GetHumanInputsForTick(t);
                        sortedPids.Clear();
                        foreach (int pid in inputs.Keys) sortedPids.Add(pid);
                        sortedPids.Sort();
                        for (int i = 0; i < sortedPids.Count; i++)
                            seekExec.ExecuteCommands(t, sortedPids[i], inputs[sortedPids[i]]);
                        seekWorld.UpdateTick(t);
                    }

                    uint h = seekWorld.ComputeStateHash();
                    if (h != finalExpectedHash) desyncs++;
                }

                return new ReplayBenchStats
                {
                    FullBytes = fullLen,
                    StrippedBytes = strippedLen,
                    DeserializeMs = rebuild.DeserializeMs,
                    SimElapsedMs = rebuild.SimElapsedMs,
                    SnapshotWriteMs = rebuild.SnapshotWriteMs,
                    TotalRebuildMs = rebuild.TotalElapsedMs,
                    SeekDesyncs = desyncs,
                };
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }
        }

        private static void SpawnBenchUnits(MiniUnitSystem units, int count)
        {
            for (int i = 0; i < count; i++)
            {
                int owner = (i % 2) + 1;
                int x = owner == 1 ? 1000 + (i * 150) : 9000 - (i * 150);
                int z = 1000 + ((i % 10) * 300);
                units.SpawnUnit(owner, x, z, 100);
            }
        }

        private static CommandExecutorCore CreateBenchExecutor(MiniUnitSystem units)
        {
            var exec = new CommandExecutorCore();
            exec.RegisterHandler(new MiniMoveHandler(units));
            exec.RegisterHandler(new MiniAttackHandler(units));
            exec.RegisterHandler(new MiniTrainHandler(units));
            exec.RegisterHandler(new MiniCustomHandler(units));
            return exec;
        }

        private sealed class HeadlessClient
        {
            private readonly string _name;
            private readonly string _joinToken;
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
            public readonly List<ChatMessage> ReceivedChats = new List<ChatMessage>();

            public int PlayerId { get; private set; }
            public bool JoinRejected { get; private set; }
            public bool IsRoomMaster { get; private set; }
            public int KnownPlayerCount { get; private set; }
            private readonly HashSet<int> _readyPlayers = new HashSet<int>();
            public bool IsPlayerReady(int pid) => _readyPlayers.Contains(pid);
            public bool GameStarted { get; private set; }
            public GameStartMessage StartMsg { get; private set; }
            public int LastExecutedTick { get; private set; } = -1;

            public HeadlessClient(string name, ITransport transport, bool recordReplay, string joinToken = "")
            {
                _name = name;
                _joinToken = joinToken ?? "";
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
                        Collector.SetSelectedUnits(new[] { PlayerId }); // ?먯떊??珥덇린 ?좊떅 ?좏깮
                    }
                    else
                    {
                        JoinRejected = true;
                    }
                });

                _msgHandler.RegisterHandler(MessageType.Chat, (_, r) =>
                {
                    ReceivedChats.Add(MessageSerializer.ReadData<ChatMessage>(r));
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

                // Lockstep 諛곗꽑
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
                    JoinToken = _joinToken
                });
                _transport.SendToFirstPeer(w, DeliveryMethod.ReliableOrdered);
            }

            public void SendChat(string message, ChatScope scope, int targetPlayerId = 0)
            {
                var w = _transport.GetWriter();
                MessageSerializer.WriteMessage(w, MessageType.Chat, new ChatMessage
                {
                    PlayerId = PlayerId,
                    Message = message,
                    Scope = (byte)scope,
                    TargetPlayerId = targetPlayerId,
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
                        RandomSeed = 0, // ?쒕쾭媛 沅뚯쐞 ?쒕뱶 ?앹꽦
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
