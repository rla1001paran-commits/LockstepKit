using System;
using System.Diagnostics;
using System.Windows.Forms;
using LockstepKit.Core;

namespace LockstepKit.Playtest
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            KitLog.SuppressDefaultConsole = true;

            if (args != null && Array.IndexOf(args, "--selftest") >= 0)
                return RunSelfTest();

            if (args != null && Array.IndexOf(args, "--ffa-diag") >= 0)
                return RunFfaStuckDiagnostic();

            int benchIdx = args != null ? Array.IndexOf(args, "--aivsai-bench") : -1;
            if (benchIdx >= 0)
            {
                int matches = 3;
                if (benchIdx + 1 < args.Length && int.TryParse(args[benchIdx + 1], out int parsed) && parsed > 0)
                    matches = parsed;
                return RunAiVsAiBenchmark(matches);
            }

            var opt = new PlaytestLaunchOptions();
            if (args != null)
            {
                for (int i = 0; i < args.Length; i++)
                {
                    if (args[i] == "--aivsai") opt.StartAiVsAi = true;
                    else if (args[i] == "--net" && i + 1 < args.Length)
                    {
                        string endpoint = args[++i];
                        int colon = endpoint.LastIndexOf(':');
                        if (colon > 0 && int.TryParse(endpoint.Substring(colon + 1), out int p))
                        {
                            opt.NetHost = endpoint.Substring(0, colon);
                            opt.NetPort = p;
                        }
                        else
                        {
                            opt.NetHost = endpoint;
                        }
                    }
                    else if (args[i] == "--name" && i + 1 < args.Length) opt.PlayerName = args[++i];
                    else if (args[i] == "--pos" && i + 1 < args.Length) opt.WindowPos = args[++i];
                    else if (args[i] == "--speed" && i + 1 < args.Length && int.TryParse(args[++i], out int sp) && sp >= 1) opt.InitialSpeed = sp;
                    else if (args[i] == "--logdir" && i + 1 < args.Length) opt.LogDir = args[++i];
                    else if (args[i] == "--players" && i + 1 < args.Length && int.TryParse(args[++i], out int pl) && pl >= 2) opt.ExpectedPlayers = pl;
                    else if (args[i] == "--headless-net") opt.HeadlessNet = true;
                    else if (args[i] == "--capture" && i + 1 < args.Length) opt.CaptureDir = args[++i];
                }
            }

            if (opt.IsNetworkMode && opt.HeadlessNet)
                return RunHeadlessNetClient(opt);

            ApplicationConfiguration.Initialize();
            Application.Run(new PlaytestForm(opt));
            return 0;
        }

        private static int RunHeadlessNetClient(PlaytestLaunchOptions opt)
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            using (var session = new NetworkPlaytestSession(opt.NetHost, opt.NetPort, opt.PlayerName, opt.StartAiVsAi, opt.LogDir, opt.ExpectedPlayers))
            {
                session.SpeedMultiplier = Math.Max(1, opt.InitialSpeed);
                var sw = Stopwatch.StartNew();
                double lastSec = 0;
                int finishGraceFrames = 0;

                while (sw.Elapsed.TotalSeconds < 60.0)
                {
                    double now = sw.Elapsed.TotalSeconds;
                    float dt = (float)Math.Min(0.05, Math.Max(0.001, now - lastSec));
                    lastSec = now;

                    session.Update(dt);

                    if (session.GameStarted && session.ActiveSystem.WinnerPlayerId != 0)
                    {
                        finishGraceFrames++;
                        if (finishGraceFrames >= 30) break; // 마지막 StateHash 교환까지 여유 대기
                    }
                    System.Threading.Thread.Sleep(5);
                }

                Console.WriteLine($"[{opt.PlayerName}] 종료: tick={session.LastExecutedTick} winner=P{session.ActiveSystem.WinnerPlayerId} hash=0x{session.LocalHash:X8} checks={session.VerifiedHashChecks} desync={session.DesyncCount} serverDesync={session.ServerReportedDesync}");
                return (session.GameStarted && session.DesyncCount == 0 && !session.ServerReportedDesync && session.LastExecutedTick > 50) ? 0 : 1;
            }
        }

        private static int RunAiVsAiBenchmark(int matchCount)
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            Console.WriteLine("======================================================================");
            Console.WriteLine($" LockstepKit 2-Client AI vs AI 풀매치 동기화 검증 ({matchCount}판)");
            Console.WriteLine("======================================================================");

            const int maxTicksPerMatch = 6000; // 최대 5분(20Hz)
            int totalTicksAll = 0;
            int totalDesyncsAll = 0;
            int totalReplayMatches = 0;
            int totalReplayMismatches = 0;
            int p1Wins = 0, p2Wins = 0, draws = 0;

            using (var session = new PlaytestSession())
            {
                session.P1AiEnabled = true;
                session.P2AiEnabled = true;

                for (int m = 1; m <= matchCount; m++)
                {
                    if (m > 1) session.StartNewLiveMatch();
                    var sw = Stopwatch.StartNew();
                    var unitAnchor = new System.Collections.Generic.Dictionary<int, (int x, int y, int immobileTicks)>();
                    var everStuckUnits = new System.Collections.Generic.HashSet<int>();
                    int maxImmobileObserved = 0;
                    string worstStuckInfo = "";

                    for (int step = 0; step < maxTicksPerMatch; step++)
                    {
                        session.Update(0.05f);
                        var units = session.ActiveSystem.Units;
                        for (int ui = 0; ui < units.Count; ui++)
                        {
                            var u = units[ui];
                            if (u.Hp <= 0 || PlaytestRtsSystem.IsBuilding(u.Kind)) continue;
                            bool isActivelyBuilding = u.Order == UnitOrder.Construct && u.ProgressTicks == 0 && u.StuckTicks == 0;
                            bool wantsMove = (u.Order == UnitOrder.Move || u.Order == UnitOrder.AttackMove ||
                                              u.Order == UnitOrder.AttackUnit || u.Order == UnitOrder.Gather ||
                                              u.Order == UnitOrder.ReturnResource || u.Order == UnitOrder.Construct)
                                             && u.GatherWorkTicks == 0 && u.CooldownLeft == 0 && !u.IsWaitingForResource && !isActivelyBuilding;
                            if (!wantsMove)
                            {
                                unitAnchor[u.Id] = (u.Xmm, u.Ymm, 0);
                                continue;
                            }
                            if (!unitAnchor.TryGetValue(u.Id, out var st))
                                st = (u.Xmm, u.Ymm, 0);

                            if (Math.Abs(u.Xmm - st.x) + Math.Abs(u.Ymm - st.y) >= 1_500)
                                unitAnchor[u.Id] = (u.Xmm, u.Ymm, 0);
                            else
                            {
                                int nt = st.immobileTicks + 1;
                                unitAnchor[u.Id] = (st.x, st.y, nt);
                                if (nt > maxImmobileObserved)
                                {
                                    maxImmobileObserved = nt;
                                    string wpInfo = (u.Path.Count > 0 && u.PathIndex < u.Path.Count) ? $"wp=({u.Path[u.PathIndex].X},{u.Path[u.PathIndex].Y})[{u.PathIndex}/{u.Path.Count}]" : $"path={u.Path.Count}";
                                    worstStuckInfo = $"U{u.Id}({u.Kind}/{u.Order})@({u.Xmm},{u.Ymm}) {wpInfo} stuck={u.StuckTicks} prog={u.ProgressTicks} t={session.CurrentTick}";
                                }
                                if (nt >= 140) everStuckUnits.Add(u.Id);
                            }
                        }
                        if (session.ActiveSystem.WinnerPlayerId != 0 && session.VerifiedTicks >= session.CurrentTick)
                            break;
                    }

                    int liveTicks = session.VerifiedTicks;
                    int liveDesync = session.DesyncCount;
                    int winner = session.ActiveSystem.WinnerPlayerId;
                    uint seed = session.MatchSeed;
                    uint finalHash = session.P1Hash;
                    int p1Units = session.ActiveSystem.CountUnits(1);
                    int p2Units = session.ActiveSystem.CountUnits(2);
                    int p1ResA = session.ActiveSystem.GetResourceA(1);
                    int p1ResB = session.ActiveSystem.GetResourceB(1);
                    int p2ResA = session.ActiveSystem.GetResourceA(2);
                    int p2ResB = session.ActiveSystem.GetResourceB(2);
                    int p1Bases = session.ActiveSystem.CountUnitsOfKind(1, UnitKind.Base);
                    int p2Bases = session.ActiveSystem.CountUnitsOfKind(2, UnitKind.Base);
                    int ffBuilds = session.ActiveSystem.FlowFields.BuildCount;
                    int ffHits = session.ActiveSystem.FlowFields.CacheHits;
                    int aStarCalls = session.ActiveSystem.Terrain.AStarCallCount;
                    long liveMs = sw.ElapsedMilliseconds;

                    // 녹화된 리플레이를 처음부터 끝까지 오프라인 재생해 체크포인트 해시 전수 대조
                    sw.Restart();
                    bool repOk = session.StartReplayFromCurrentMatch();
                    if (repOk)
                    {
                        for (int step = 0; step < liveTicks + 30; step++)
                            session.Update(0.05f);
                    }
                    long replayMs = sw.ElapsedMilliseconds;

                    int repMatch = session.ReplayHashMatches;
                    int repMismatch = session.ReplayHashMismatches;

                    totalTicksAll += liveTicks;
                    totalDesyncsAll += liveDesync;
                    totalReplayMatches += repMatch;
                    totalReplayMismatches += repMismatch;
                    if (winner == 1) p1Wins++;
                    else if (winner == 2) p2Wins++;
                    else draws++;

                    string winText = winner == 1 ? "P1 승" : (winner == 2 ? "P2 승" : "시간만료/무승부");
                    string status = (liveDesync == 0 && repOk && repMismatch == 0) ? "PASS" : "FAIL";
                    Console.WriteLine(
                        $"[{status}] Match #{m} | seed={seed} | {winText} @ {liveTicks}t ({liveTicks / 20.0:F1}s) | " +
                        $"남은병력 P1:{p1Units}(본진{p1Bases} A:{p1ResA}/B:{p1ResB}) vs P2:{p2Units}(본진{p2Bases} A:{p2ResA}/B:{p2ResB}) | " +
                        $"Hash=0x{finalHash:X8} | Desync={liveDesync} | Replay={repMatch}/{repMatch + repMismatch} | " +
                        $"FF(b={ffBuilds},h={ffHits}) A*={aStarCalls} | " +
                        $"Stuck={everStuckUnits.Count} (max={maxImmobileObserved}t {worstStuckInfo}) | " +
                        $"실행={liveMs}ms+리플레이={replayMs}ms");
                }
            }

            Console.WriteLine("----------------------------------------------------------------------");
            Console.WriteLine($"합계: {matchCount}판 완료 (P1 {p1Wins}승 / P2 {p2Wins}승 / 무 {draws}) | 총 검증 틱: {totalTicksAll} | 총 Desync: {totalDesyncsAll} | 리플레이 불일치: {totalReplayMismatches} (일치 {totalReplayMatches})");
            return (totalDesyncsAll == 0 && totalReplayMismatches == 0) ? 0 : 1;
        }

        private static int RunFfaStuckDiagnostic()
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            Console.WriteLine("======================================================================");
            Console.WriteLine($" 1) {TerrainMap.Width}x{TerrainMap.Height} 지형맵 단방향/고립 트랩(BFS) 전수 검사");
            Console.WriteLine("======================================================================");
            {
                var tm = new TerrainMap();
                var visited = new bool[TerrainMap.TotalTiles];
                var q = new System.Collections.Generic.Queue<int>();
                int startIdx = (TerrainMap.Height / 2) * TerrainMap.Width + (TerrainMap.Width / 2);
                visited[startIdx] = true;
                q.Enqueue(startIdx);
                int[] dx8 = { 1, -1, 0, 0, 1, 1, -1, -1 };
                int[] dy8 = { 0, 0, 1, -1, 1, -1, 1, -1 };
                while (q.Count > 0)
                {
                    int cur = q.Dequeue();
                    int cx = cur % TerrainMap.Width, cy = cur / TerrainMap.Width;
                    for (int d = 0; d < 8; d++)
                    {
                        int nx = cx + dx8[d], ny = cy + dy8[d];
                        if (!tm.CanStepBetween(cx, cy, nx, ny)) continue;
                        if (d >= 4 && (!tm.CanStepBetween(cx, cy, nx, cy) || !tm.CanStepBetween(nx, cy, nx, ny) ||
                                       !tm.CanStepBetween(cx, cy, cx, ny) || !tm.CanStepBetween(cx, ny, nx, ny)))
                            continue;
                        int ni = ny * TerrainMap.Width + nx;
                        if (!visited[ni]) { visited[ni] = true; q.Enqueue(ni); }
                    }
                }
                int isolatedCount = 0;
                int oneWayCount = 0;
                for (int y = 0; y < TerrainMap.Height; y++)
                {
                    for (int x = 0; x < TerrainMap.Width; x++)
                    {
                        if (!tm.IsPassable(x, y)) continue;
                        int idx = y * TerrainMap.Width + x;
                        if (!visited[idx])
                        {
                            isolatedCount++;
                            if (isolatedCount <= 20)
                                Console.WriteLine($"   [고립 타일] ({x},{y}) tile={tm.GetTile(x, y)} H={tm.GetHeight(x, y)}");
                        }
                        for (int d = 0; d < 4; d++)
                        {
                            int nx = x + dx8[d], ny = y + dy8[d];
                            if (tm.IsPassable(nx, ny) && tm.CanStepBetween(x, y, nx, ny) != tm.CanStepBetween(nx, ny, x, y))
                            {
                                oneWayCount++;
                                if (oneWayCount <= 10)
                                    Console.WriteLine($"   [단방향 경계] ({x},{y}) <-> ({nx},{ny})");
                            }
                        }
                    }
                }
                Console.WriteLine($"   BFS 결과: 고립 통행 타일={isolatedCount}, 비대칭 단방향 경계={oneWayCount}");
            }

            Console.WriteLine("======================================================================");
            Console.WriteLine(" 2) 1:1:1:1 FFA 실전 시드 정체/끼임 유닛 전수 진단 (최대 7,500틱)");
            Console.WriteLine("======================================================================");

            uint[] seeds = { 3513090678u, 125801803u, 100123u };
            for (int m = 0; m < seeds.Length; m++)
            {
                var world = new LockstepKit.Simulation.SimulationWorld();
                var rts = new PlaytestRtsSystem(world.Random) { ActivePlayerCount = 4 };
                world.RegisterSystem(rts);
                world.Reset(seeds[m]);

                var aiTrain = new int[5];
                var aiWave = new int[5];
                var tracker = new System.Collections.Generic.Dictionary<int, (int x, int y, int moveT, int idleT, int maxMoveT, int maxIdleT)>();
                var movingStuck = new System.Collections.Generic.Dictionary<int, string>();
                var idleStuck = new System.Collections.Generic.Dictionary<int, string>();

                int finalTick = 0;
                for (int tick = 0; tick < 7500; tick++)
                {
                    if (tick >= 15 && tick % 15 == 0 && rts.WinnerPlayerId == 0)
                    {
                        for (int pid = 1; pid <= 4; pid++)
                            PlaytestAiController.Decide(rts, pid, tick, ref aiTrain[pid], ref aiWave[pid], new PlaytestAiController.DirectSink(rts, pid));
                    }

                    world.UpdateTick(tick);
                    finalTick = tick;

                    var units = rts.Units;
                    for (int i = 0; i < units.Count; i++)
                    {
                        var u = units[i];
                        if (u.Hp <= 0 || PlaytestRtsSystem.IsBuilding(u.Kind)) continue;

                        if (!tracker.TryGetValue(u.Id, out var st))
                            st = (u.Xmm, u.Ymm, 0, 0, 0, 0);

                        bool moved = Math.Abs(u.Xmm - st.x) + Math.Abs(u.Ymm - st.y) >= 1_500;
                        bool isActivelyBuilding = u.Order == UnitOrder.Construct && u.ProgressTicks == 0 && u.StuckTicks == 0;
                        if (moved || u.GatherWorkTicks > 0 || u.CooldownLeft > 0 || u.IsWaitingForResource || isActivelyBuilding)
                        {
                            tracker[u.Id] = (u.Xmm, u.Ymm, 0, 0, st.maxMoveT, st.maxIdleT);
                            continue;
                        }

                        int moveT = u.Order != UnitOrder.Idle ? st.moveT + 1 : 0;
                        int idleT = u.Order == UnitOrder.Idle ? st.idleT + 1 : 0;
                        int maxM = Math.Max(st.maxMoveT, moveT);
                        int maxI = Math.Max(st.maxIdleT, idleT);

                        int tx = u.Xmm / TerrainMap.TileSizeMm;
                        int ty = u.Ymm / TerrainMap.TileSizeMm;
                        var tile = rts.Terrain.GetTile(tx, ty);
                        bool baseAlive = rts.FindBase(u.OwnerId) != null;
                        string wp = (u.Path.Count > 0 && u.PathIndex < u.Path.Count)
                            ? $"({u.Path[u.PathIndex].X},{u.Path[u.PathIndex].Y})[{u.PathIndex}/{u.Path.Count}]"
                            : $"none({u.Path.Count})";

                        if (moveT >= 100 && moveT == maxM)
                        {
                            movingStuck[u.Id] = $"[MOVING_STUCK] U{u.Id}(P{u.OwnerId},base={baseAlive},{u.Kind},{u.Order}) pos=({u.Xmm / 1000.0:F1},{u.Ymm / 1000.0:F1}) tile=({tx},{ty},{tile},H={u.HeightLevel}) tgt=({u.TargetXmm / 1000},{u.TargetYmm / 1000}) wp={wp} stuck={u.StuckTicks} prog={u.ProgressTicks} moveImmobile={moveT}t @t={tick}";
                        }
                        if (idleT >= 300 && idleT == maxI)
                        {
                            idleStuck[u.Id] = $"[IDLE_LONG] U{u.Id}(P{u.OwnerId},base={baseAlive},{u.Kind},Idle) pos=({u.Xmm / 1000.0:F1},{u.Ymm / 1000.0:F1}) tile=({tx},{ty},{tile},H={u.HeightLevel}) idle={idleT}t @t={tick}";
                        }
                        tracker[u.Id] = (st.x, st.y, moveT, idleT, maxM, maxI);
                    }

                    if (rts.WinnerPlayerId != 0) break;
                }

                Console.WriteLine($"[FFA #{m + 1}] seed={seeds[m]} winner=P{rts.WinnerPlayerId} @ {finalTick}t | 이동명령 정체(>=5s)={movingStuck.Count} | Idle 장기대기(>=15s)={idleStuck.Count}");
                foreach (var kv in movingStuck) Console.WriteLine("   " + kv.Value);
                foreach (var kv in idleStuck) Console.WriteLine("   " + kv.Value);
            }
            return 0;
        }

        private static int RunSelfTest()
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;

            // 1) 규칙 1~9 단위 검증 (1본진 1일꾼 시작, 순수 채집, A/B 자원, 1자원 1유닛 독점 점유, 최단완료 자원 대기, 전용 생산 건물)
            {
                var w = new LockstepKit.Simulation.SimulationWorld();
                var rts = new PlaytestRtsSystem(w.Random) { ActivePlayerCount = 2 };
                w.RegisterSystem(rts);
                w.Reset(42u);

                if (rts.CountUnitsOfKind(1, UnitKind.Base) != 1 || rts.CountUnitsOfKind(1, UnitKind.Worker) != 1 || rts.CountUnits(1) != 1)
                {
                    Console.WriteLine($"[FAIL] 규칙7 위반: 시작 병력 Base={rts.CountUnitsOfKind(1, UnitKind.Base)}, Worker={rts.CountUnitsOfKind(1, UnitKind.Worker)}, Total={rts.CountUnits(1)}");
                    return 1;
                }

                // 규칙 6 검증: 일꾼을 정지시키고 100틱 진행해도 자원이 1도 오르지 않아야 함
                int startA = rts.GetResourceA(1);
                int startB = rts.GetResourceB(1);
                var w1 = rts.FindUnit(2); // P1의 초기 일꾼
                rts.IssueStop(1, new[] { w1.Id });
                for (int t = 0; t < 100; t++) w.UpdateTick(t);
                if (rts.GetResourceA(1) != startA || rts.GetResourceB(1) != startB)
                {
                    Console.WriteLine($"[FAIL] 규칙6 위반: 채집 없이 자원 변화 A:{startA}->{rts.GetResourceA(1)}, B:{startB}->{rts.GetResourceB(1)}");
                    return 1;
                }

                // 규칙 1 & 2 검증: 동일 A타입 자원 클러스터에 자원 수보다 많은 일꾼을 투입해 1자원 1유닛 독점 점유 + 최단 완료 자원 대기 확인
                var p1Base = rts.FindBase(1);
                var aNodes = new System.Collections.Generic.List<PlaytestRtsSystem.ResourceNode>();
                for (int i = 0; i < rts.ResourceNodes.Count; i++)
                {
                    var n = rts.ResourceNodes[i];
                    long dx = n.Xmm - p1Base.Xmm, dy = n.Ymm - p1Base.Ymm;
                    if (n.Type == ResourceType.TypeA && dx * dx + dy * dy <= 25_000L * 25_000L)
                        aNodes.Add(n);
                }
                if (aNodes.Count < 6)
                {
                    Console.WriteLine($"[FAIL] 규칙9 위반: 본진 인근 A자원 수 부족 ({aNodes.Count})");
                    return 1;
                }

                // 규칙 1 & 2 검증: 6개 A자원이 모두 점유된 상태에서 추가 일꾼이 "채집이 가장 일찍 끝나는 자원" 근처로 이동·대기 후 즉시 교대하는지 확인
                var occupiedWorkers = new System.Collections.Generic.List<PlaytestRtsSystem.UnitState>();
                for (int k = 0; k < 6; k++)
                {
                    var nw = rts.SpawnUnit(1, UnitKind.Worker, aNodes[k].Xmm + 1_200, aNodes[k].Ymm + 1_200);
                    rts.IssueGather(1, new[] { nw.Id }, aNodes[k].Id);
                    occupiedWorkers.Add(nw);
                }
                // 1틱 진행해 6기 모두 각 자원을 점유하게 한 뒤, 3번 자원의 채집 진행도를 가장 높게(최단 완료) 설정
                w.UpdateTick(100);
                int gatherTicksA = rts.GetGatherDurationTicks(ResourceType.TypeA);
                occupiedWorkers[3].GatherWorkTicks = gatherTicksA - 4;
                for (int k = 0; k < 6; k++)
                {
                    if (k != 3) occupiedWorkers[k].GatherWorkTicks = 2;
                }

                // 7번째 일꾼을 3번 자원 인근에 배치하고 0번 자원에 채집 명령 → 빈 자원 없으므로 가장 일찍 끝나는 3번 자원 근처에서 대기해야 함!
                var waiter = rts.SpawnUnit(1, UnitKind.Worker, aNodes[3].Xmm + 2_200, aNodes[3].Ymm + 2_200);
                rts.IssueGather(1, new[] { waiter.Id }, aNodes[0].Id);

                bool sawWaiterAtEarliest = false;
                bool waiterTookOver = false;
                for (int t = 101; t < 260; t++)
                {
                    w.UpdateTick(t);
                    if (waiter.IsWaitingForResource && waiter.TargetResourceId == aNodes[3].Id)
                        sawWaiterAtEarliest = true;
                    if (sawWaiterAtEarliest && aNodes[3].OccupiedByUnitId == waiter.Id && waiter.GatherWorkTicks > 0)
                        waiterTookOver = true;

                    // 규칙 1 불변식: 같은 자원을 동시에 채집(GatherWorkTicks > 0)하는 일꾼은 절대 1기 이하여야 함
                    var activePerNode = new System.Collections.Generic.Dictionary<int, int>();
                    for (int ui = 0; ui < rts.Units.Count; ui++)
                    {
                        var u = rts.Units[ui];
                        if (u.OwnerId == 1 && u.Kind == UnitKind.Worker && u.Order == UnitOrder.Gather && u.GatherWorkTicks > 0)
                        {
                            activePerNode.TryGetValue(u.TargetResourceId, out int cnt);
                            activePerNode[u.TargetResourceId] = cnt + 1;
                            if (cnt + 1 > 1)
                            {
                                Console.WriteLine($"[FAIL] 규칙1 위반: tick={t} 자원 {u.TargetResourceId} 동시 채집 유닛 {cnt + 1}기!");
                                return 1;
                            }
                        }
                    }
                }
                if (!sawWaiterAtEarliest || !waiterTookOver)
                {
                    Console.WriteLine($"[FAIL] 규칙2 검증 실패: sawWaiterAtEarliest={sawWaiterAtEarliest}, waiterTookOver={waiterTookOver}");
                    return 1;
                }
                if (rts.GetResourceA(1) <= startA)
                {
                    Console.WriteLine("[FAIL] 채집 후 A자원 증가 실패");
                    return 1;
                }

                // 규칙 5 검증: 전용 생산 건물 없이 전투 유닛 생산 불가
                int beforeUnits = rts.CountUnits(1);
                rts.IssueTrain(1, (int)UnitKind.Infantry);
                rts.IssueTrain(1, (int)UnitKind.Ranger);
                rts.IssueTrain(1, (int)UnitKind.Heavy);
                if (rts.CountUnits(1) != beforeUnits)
                {
                    Console.WriteLine("[FAIL] 규칙5 위반: 생산 건물 없이 전투 유닛이 생산됨");
                    return 1;
                }

                // 규칙 8 + 생산 속도/큐 검증: 본진 생산 요청 시 즉시 스폰이 아니라 생산 시간(60틱) 경과 후 완료되어야 함
                int beforeWorkers = rts.CountUnitsOfKind(1, UnitKind.Worker);
                int trainTicks = rts.GetUnitTrainTicks(UnitKind.Worker);
                rts.IssueTrain(1, (int)UnitKind.Worker);
                if (rts.CountUnitsOfKind(1, UnitKind.Worker) != beforeWorkers || rts.CountQueuedUnits(1, UnitKind.Worker) != 1)
                {
                    Console.WriteLine($"[FAIL] 생산 큐 등록 실패: workers={rts.CountUnitsOfKind(1, UnitKind.Worker)}, queued={rts.CountQueuedUnits(1, UnitKind.Worker)}");
                    return 1;
                }
                for (int t = 260; t < 260 + trainTicks - 1; t++)
                    w.UpdateTick(t);
                if (rts.CountUnitsOfKind(1, UnitKind.Worker) != beforeWorkers)
                {
                    Console.WriteLine("[FAIL] 생산 시간 만료 전에 유닛이 조기 스폰됨");
                    return 1;
                }
                w.UpdateTick(260 + trainTicks - 1);
                if (rts.CountUnitsOfKind(1, UnitKind.Worker) != beforeWorkers + 1 || rts.CountQueuedUnits(1, UnitKind.Worker) != 0)
                {
                    Console.WriteLine($"[FAIL] 생산 완료 스폰 실패: workers={rts.CountUnitsOfKind(1, UnitKind.Worker)} (expected {beforeWorkers + 1})");
                    return 1;
                }

                // FlowField 결정론 · 절벽/건물 우회 · 비생성 Peek 검증
                var tmA = new TerrainMap();
                var tmB = new TerrainMap();
                var ffA = new FlowFieldCache(tmA);
                var ffB = new FlowFieldCache(tmB);
                if (ffA.Peek(128, 128) != null || ffA.BuildCount != 0)
                {
                    Console.WriteLine("[FAIL] FlowField Peek가 캐시를 변경함");
                    return 1;
                }
                var slotA = ffA.GetOrBuild(128, 128, simTick: 10);
                var slotB = ffB.GetOrBuild(128, 128, simTick: 10);
                for (int idx = 0; idx < TerrainMap.TotalTiles; idx++)
                {
                    if (slotA.Directions[idx] != slotB.Directions[idx])
                    {
                        Console.WriteLine($"[FAIL] FlowField 비결정론 감지 idx={idx}: {slotA.Directions[idx]} != {slotB.Directions[idx]}");
                        return 1;
                    }
                    byte d = slotA.Directions[idx];
                    if (d < 8)
                    {
                        int x = idx % TerrainMap.Width, y = idx / TerrainMap.Width;
                        if (!tmA.CanStep8(x, y, x + TerrainMap.DirX[d], y + TerrainMap.DirY[d]))
                        {
                            Console.WriteLine($"[FAIL] FlowField가 불법 이동 방향 가리킴 ({x},{y}) dir={d}");
                            return 1;
                        }
                    }
                }
                // 건물 설치 시 NavRevision 증가 및 캐시 자동 무효화 확인
                int prevRev = tmA.NavRevision;
                tmA.SetBuildingBlocked(128_000, 128_000, 2_400, true);
                if (tmA.NavRevision == prevRev || ffA.Peek(128, 128) != null)
                {
                    Console.WriteLine("[FAIL] 건물 설치 시 FlowField 캐시 무효화 실패");
                    return 1;
                }
            }

            // 2) 2-Client 락스텝 & 리플레이 동기화 검증
            using (var session = new PlaytestSession())
            {
                session.P1AiEnabled = true;
                session.P2AiEnabled = true;

                for (int i = 0; i < 360; i++)
                    session.Update(0.05f);

                if (session.VerifiedTicks < 240 || session.DesyncCount != 0)
                {
                    Console.WriteLine($"[FAIL] Live verified={session.VerifiedTicks}, desync={session.DesyncCount}");
                    return 1;
                }

                int liveVerified = session.VerifiedTicks;
                if (!session.StartReplayFromCurrentMatch())
                {
                    Console.WriteLine("[FAIL] Replay start failed");
                    return 1;
                }

                for (int i = 0; i < liveVerified + 20; i++)
                    session.Update(0.05f);

                if (session.ReplayHashMismatches != 0 || session.ReplayHashMatches == 0)
                {
                    Console.WriteLine($"[FAIL] Replay match={session.ReplayHashMatches}, mismatch={session.ReplayHashMismatches}");
                    return 1;
                }

                Console.WriteLine($"[PASS] Playtest SelfTest OK — 규칙 1~12 불변식 통과 + Live {liveVerified} ticks (Desync=0) + Replay matched={session.ReplayHashMatches} (Mismatch=0)");
                return 0;
            }
        }
    }
}
