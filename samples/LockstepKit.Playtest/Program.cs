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
                            bool wantsMove = (u.Order == UnitOrder.Move || u.Order == UnitOrder.AttackMove ||
                                              u.Order == UnitOrder.AttackUnit || u.Order == UnitOrder.Gather ||
                                              u.Order == UnitOrder.ReturnResource || u.Order == UnitOrder.Construct)
                                             && u.GatherWorkTicks == 0 && u.CooldownLeft == 0;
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
                    int p1Res = session.ActiveSystem.GetResource(1);
                    int p2Res = session.ActiveSystem.GetResource(2);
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
                        $"남은병력 P1:{p1Units}(자원{p1Res}) vs P2:{p2Units}(자원{p2Res}) | " +
                        $"Hash=0x{finalHash:X8} | Desync={liveDesync} | Replay={repMatch}/{repMatch + repMismatch} | " +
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
            Console.WriteLine(" 1) 128x128 지형맵 단방향/고립 트랩(BFS) 전수 검사");
            Console.WriteLine("======================================================================");
            {
                var tm = new TerrainMap();
                var visited = new bool[TerrainMap.TotalTiles];
                var q = new System.Collections.Generic.Queue<int>();
                int startIdx = 64 * TerrainMap.Width + 64;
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

            uint[] seeds = { 3513090678u, 125801803u, 100123u, 20261220u, 777777u };
            for (int m = 0; m < seeds.Length; m++)
            {
                var world = new LockstepKit.Simulation.SimulationWorld();
                var rts = new PlaytestRtsSystem(world.Random) { ActivePlayerCount = 4 };
                world.RegisterSystem(rts);
                world.Reset(seeds[m]);

                var aiTrain = new int[5];
                var tracker = new System.Collections.Generic.Dictionary<int, (int x, int y, int moveT, int idleT, int maxMoveT, int maxIdleT)>();
                var movingStuck = new System.Collections.Generic.Dictionary<int, string>();
                var idleStuck = new System.Collections.Generic.Dictionary<int, string>();

                int finalTick = 0;
                for (int tick = 0; tick < 7500; tick++)
                {
                    if (tick >= 15 && tick % 15 == 0 && rts.WinnerPlayerId == 0)
                    {
                        for (int pid = 1; pid <= 4; pid++)
                            StepFfaAi(rts, pid, tick, ref aiTrain[pid]);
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
                        if (moved || u.GatherWorkTicks > 0 || u.CooldownLeft > 0)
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

        private static void StepFfaAi(PlaytestRtsSystem rts, int playerId, int tick, ref int trainIdx)
        {
            int res = rts.GetResource(playerId);
            var myBase = rts.FindBase(playerId);

            var idleWorkers = new System.Collections.Generic.List<int>();
            for (int i = 0; i < rts.Units.Count; i++)
            {
                var u = rts.Units[i];
                if (u.OwnerId == playerId && u.Hp > 0 && u.Kind == UnitKind.Worker && u.Order == UnitOrder.Idle)
                    idleWorkers.Add(u.Id);
            }
            if (idleWorkers.Count > 0 && myBase != null)
            {
                var rn = rts.FindNearestResourceNode(myBase.Xmm, myBase.Ymm, 220_000, playerId);
                if (rn != null) rts.IssueGather(playerId, idleWorkers.ToArray(), rn.Id);
            }

            int workers = rts.CountUnitsOfKind(playerId, UnitKind.Worker);
            int totalBarracks = rts.CountUnitsOfKind(playerId, UnitKind.Barracks, completedOnly: false);
            int readyBarracks = rts.CountUnitsOfKind(playerId, UnitKind.Barracks, completedOnly: true);
            int totalTurrets = rts.CountUnitsOfKind(playerId, UnitKind.Turret, completedOnly: false);

            if (myBase != null && totalBarracks == 0 && res >= PlaytestRtsSystem.GetUnitCost(UnitKind.Barracks))
            {
                if (PlaytestSession.TryFindBuildSpot(rts, myBase, UnitKind.Barracks, out int bx, out int by))
                { rts.IssueBuild(playerId, Array.Empty<int>(), (int)UnitKind.Barracks, bx, by); res -= PlaytestRtsSystem.GetUnitCost(UnitKind.Barracks); }
            }
            else if (myBase != null && workers < 6 && res >= PlaytestRtsSystem.GetUnitCost(UnitKind.Worker))
            {
                rts.IssueTrain(playerId, (int)UnitKind.Worker); res -= PlaytestRtsSystem.GetUnitCost(UnitKind.Worker);
            }
            else if (myBase != null && totalBarracks >= 1 && totalTurrets < 2 && tick > 150 && res >= PlaytestRtsSystem.GetUnitCost(UnitKind.Turret) + 40)
            {
                if (PlaytestSession.TryFindBuildSpot(rts, myBase, UnitKind.Turret, out int tx, out int ty))
                { rts.IssueBuild(playerId, Array.Empty<int>(), (int)UnitKind.Turret, tx, ty); res -= PlaytestRtsSystem.GetUnitCost(UnitKind.Turret); }
            }
            else if (myBase != null && totalBarracks < 2 && tick > 450 && res >= PlaytestRtsSystem.GetUnitCost(UnitKind.Barracks) + 80)
            {
                if (PlaytestSession.TryFindBuildSpot(rts, myBase, UnitKind.Barracks, out int bx, out int by))
                { rts.IssueBuild(playerId, Array.Empty<int>(), (int)UnitKind.Barracks, bx, by); res -= PlaytestRtsSystem.GetUnitCost(UnitKind.Barracks); }
            }

            UnitKind[] cycle = playerId switch
            {
                1 => new[] { UnitKind.Infantry, UnitKind.Heavy, UnitKind.Ranger, UnitKind.Infantry },
                2 => new[] { UnitKind.Ranger, UnitKind.Infantry, UnitKind.Ranger, UnitKind.Heavy },
                3 => new[] { UnitKind.Ranger, UnitKind.Heavy, UnitKind.Infantry, UnitKind.Ranger },
                _ => new[] { UnitKind.Infantry, UnitKind.Infantry, UnitKind.Heavy, UnitKind.Ranger }
            };
            var want = cycle[trainIdx % cycle.Length];
            if (readyBarracks > 0 && res >= PlaytestRtsSystem.GetUnitCost(want) && rts.CountUnits(playerId) < 30)
            {
                rts.IssueTrain(playerId, (int)want);
                trainIdx++;
            }

            int wavePhase = (playerId - 1) * 10;
            if ((tick + wavePhase) % 40 == 0)
            {
                int refX = myBase != null ? myBase.Xmm : ((playerId == 1 || playerId == 3) ? 16_000 : 112_000);
                int refY = myBase != null ? myBase.Ymm : (playerId <= 2 ? 16_000 : 112_000);
                var enemyBase = rts.FindNearestEnemyBase(playerId, refX, refY);

                var idleSquad = new System.Collections.Generic.List<int>();
                int myCenterUnits = 0, enemyCenterUnits = 0;
                const int cx = PlaytestRtsSystem.MapWidthMm / 2, cy = PlaytestRtsSystem.MapHeightMm / 2;
                const long centerRadiusSq = 28_000L * 28_000L;
                PlaytestRtsSystem.UnitState threatNearBase = null;
                const long threatRangeSq = 24_000L * 24_000L;

                for (int i = 0; i < rts.Units.Count; i++)
                {
                    var u = rts.Units[i];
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
                    rts.IssueMove(playerId, idleSquad.ToArray(), threatNearBase.Xmm, threatNearBase.Ymm, true);
                else if (idleSquad.Count >= 2 || (idleSquad.Count >= 1 && (tick + wavePhase) % 80 == 0))
                {
                    bool pushEnemyBase = (enemyCenterUnits == 0 && myCenterUnits >= 8 && tick > 320 && enemyBase != null);
                    int tx = pushEnemyBase ? enemyBase.Xmm : cx + ((playerId % 2 == 0 ? 1 : -1) * 3_000);
                    int ty = pushEnemyBase ? enemyBase.Ymm : cy + ((playerId <= 2 ? -1 : 1) * 3_000);
                    rts.IssueMove(playerId, idleSquad.ToArray(), tx, ty, true);
                }
            }
        }

        private static int RunSelfTest()
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            using (var session = new PlaytestSession())
            {
                session.IssueTrain(UnitKind.Infantry);
                session.IssueMove(new[] { 2, 3, 4, 5, 6 }, 25_000, 12_000, attackMove: true);

                for (int i = 0; i < 180; i++)
                {
                    if (i == 60) session.IssueTrain(UnitKind.Heavy);
                    if (i == 90) session.IssueHeal(new[] { 2, 3, 4, 5, 6 });
                    session.Update(0.05f);
                }

                if (session.VerifiedTicks < 120 || session.DesyncCount != 0)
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

                Console.WriteLine($"[PASS] Playtest SelfTest OK — Live {liveVerified} ticks (Desync=0), Replay checkpoints matched={session.ReplayHashMatches} (Mismatch=0)");
                return 0;
            }
        }
    }
}
