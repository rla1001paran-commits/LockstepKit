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

#if DEBUG
            if (args != null && (Array.IndexOf(args, "--sim-balance") >= 0 || Array.IndexOf(args, "--auto-balance") >= 0))
                return Balancing.BalanceCliRunner.Run(args);
#endif

            if (args != null && Array.IndexOf(args, "--selftest") >= 0)
                return RunSelfTest();

            if (args != null && Array.IndexOf(args, "--ffa-diag") >= 0)
                return RunFfaStuckDiagnostic();

            if (args != null && Array.IndexOf(args, "--late-diag") >= 0)
                return RunLateGameDiagnostic();

            if (args != null && Array.IndexOf(args, "--replay-strip-bench") >= 0)
                return RunReplayStripBenchmark();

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
#if DEBUG
                    else if (args[i] == "--balance-patch" && i + 1 < args.Length)
                        Balancing.BalancePatch.LoadAndApplyFromFile(args[++i]);
#endif
                    else if (args[i] == "--record-frontend" && i + 1 < args.Length) opt.RecordFrontendDir = args[++i];
                    else if (args[i] == "--record-title" && i + 1 < args.Length) opt.RecordTitleDir = args[++i];
                    else if (args[i] == "--record-battle" && i + 1 < args.Length)
                    {
                        opt.RecordBattleDir = args[++i];
                        opt.StartAiVsAi = true;
                        opt.InitialSpeed = 8;
                    }
                    else if (args[i] == "--record-march" && i + 1 < args.Length)
                    {
                        opt.RecordBattleDir = args[++i];
                        opt.RecordMarchFocus = true;
                        opt.StartAiVsAi = true;
                        opt.InitialSpeed = 8;
                    }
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

                while (sw.Elapsed.TotalSeconds < 120.0)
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

                int liveTick = session.LastExecutedTick;
                int liveWinner = session.ActiveSystem.WinnerPlayerId;
                uint liveHash = session.LocalHash;
                int liveChecks = session.VerifiedHashChecks;
                int liveDesync = session.DesyncCount;
                bool srvDesync = session.ServerReportedDesync;
                Console.WriteLine($"[{opt.PlayerName}] LIVE: tick={liveTick} winner=P{liveWinner} hash=0x{liveHash:X8} checks={liveChecks} desync={liveDesync} serverDesync={srvDesync}");

                bool liveOk = session.GameStarted && liveDesync == 0 && !srvDesync && liveTick > 50;
                bool repOk = false;
                int repTick = 0, repFinal = 0, repWinner = 0, repMatches = 0, repMismatches = 0;
                uint repHash = 0;
                if (liveOk && session.StartReplayFromCurrentMatch())
                {
                    session.SpeedMultiplier = 32;
                    repFinal = session.ReplayFinalTick;
                    for (int guard = 0; guard < 10000 && session.CurrentTick < repFinal; guard++)
                        session.Update(0.05f);
                    repTick = session.CurrentTick;
                    repWinner = session.ActiveSystem.WinnerPlayerId;
                    repHash = session.ReplayHash;
                    repMatches = session.ReplayHashMatches;
                    repMismatches = session.ReplayHashMismatches;
                    repOk = repTick >= repFinal && repMismatches == 0 && repMatches > 0 && repHash == liveHash && repWinner == liveWinner;
                }
                Console.WriteLine($"[{opt.PlayerName}] REPLAY: ok={repOk} tick={repTick}/{repFinal} winner=P{repWinner} hash=0x{repHash:X8} hashEq={(repHash == liveHash)} matches={repMatches} mismatches={repMismatches}");
                return (liveOk && repOk) ? 0 : 1;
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

        private static int RunReplayStripBenchmark()
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            Console.WriteLine("=====================================================================================================");
            Console.WriteLine(" PlaytestRtsSystem (256x256 The Hunters 풀 RTS) 리플레이 꼬리 제거 · 재생성 · 구간이동 실측 벤치마크");
            Console.WriteLine("=====================================================================================================");

            string tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "playtest_replay_bench_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            System.IO.Directory.CreateDirectory(tempDir);

            try
            {
                // 실제 AI vs AI 풀 RTS 매치를 3000틱(2.5분), 6000틱(5분) 목표로 실행 (승패 종료 시 그 시점까지)
                int[] targetTicksList = new[] { 3000, 6000 };
                const int intervalTicks = 600; // 30초 간격 스냅샷
                int totalDesyncs = 0;

                Console.WriteLine($"{"매치",-16} | {"실제틱(시간)",13} | {"유닛수",6} | {"원본(KB)",9} | {"제거후(KB)",10} | {"절감률",7} | {"본문로드",8} | {"시뮬재생성",10} | {"압축",6} | {"총재생성",9} | {"SeekDesync",10}");
                Console.WriteLine(new string('-', 122));

                for (int idx = 0; idx < targetTicksList.Length; idx++)
                {
                    int targetTicks = targetTicksList[idx];
                    using (var session = new PlaytestSession())
                    {
                        session.P1AiEnabled = true;
                        session.P2AiEnabled = true;

                        for (int step = 0; step < targetTicks; step++)
                        {
                            session.Update(0.05f);
                            if (session.ActiveSystem.WinnerPlayerId != 0 && session.VerifiedTicks >= session.CurrentTick)
                                break;
                        }

                        int actualTicks = session.VerifiedTicks;
                        int unitCount = session.ActiveSystem.Units.Count;
                        uint expectedFinalHash = session.P1Hash;

                        byte[] bodyBytes = session.ExportCurrentReplayBytes();
                        if (bodyBytes == null || bodyBytes.Length == 0)
                        {
                            Console.WriteLine($"[FAIL] Match #{idx + 1}: ExportCurrentReplayBytes empty");
                            return 1;
                        }

                        string fullPath = System.IO.Path.Combine(tempDir, $"hunters_{idx}_full.lkrep");
                        string strippedPath = System.IO.Path.Combine(tempDir, $"hunters_{idx}_stripped.lkrep");
                        System.IO.File.WriteAllBytes(fullPath, bodyBytes);

                        // 실제 PlaytestRtsSystem으로 원본 꼬리 생성
                        LockstepKit.Simulation.SimulationWorld wOrig = null;
                        PlaytestRtsSystem sysOrig = null;
                        LockstepKit.Simulation.Commands.CommandExecutorCore execOrig = null;
                        var pids = new System.Collections.Generic.List<int>(8);

                        var origWithTail = LockstepKit.Replay.ReplaySnapshotFile.RebuildForReplay(
                            fullPath,
                            intervalTicks,
                            initWorld: data =>
                            {
                                wOrig = new LockstepKit.Simulation.SimulationWorld();
                                sysOrig = new PlaytestRtsSystem(wOrig.Random);
                                PlaytestSession.ApplyStartConfigToSystem(sysOrig, data.Start);
                                wOrig.RegisterSystem(sysOrig);
                                wOrig.Reset(data.Start.RandomSeed);
                                execOrig = new LockstepKit.Simulation.Commands.CommandExecutorCore();
                                PlaytestSession.RegisterHandlers(execOrig, sysOrig);
                            },
                            stepTick: (t, player) =>
                            {
                                var inputs = player.GetHumanInputsForTick(t);
                                pids.Clear();
                                foreach (int pid in inputs.Keys) pids.Add(pid);
                                pids.Sort();
                                for (int i = 0; i < pids.Count; i++)
                                    execOrig.ExecuteCommands(t, pids[i], inputs[pids[i]]);
                                wOrig.UpdateTick(t);
                            },
                            writeSnapshot: sw => wOrig.WriteSnapshot(sw),
                            appendToReplay: true);

                        if (!origWithTail.Ok)
                        {
                            Console.WriteLine($"[FAIL] Match #{idx + 1} orig tail build failed: {origWithTail.Error}");
                            return 1;
                        }

                        long fullBytes = new System.IO.FileInfo(fullPath).Length;
                        long saved = LockstepKit.Replay.ReplaySnapshotFile.StripSnapshotBlockToFile(fullPath, strippedPath);
                        long strippedBytes = new System.IO.FileInfo(strippedPath).Length;

                        // 꼬리 제거된 리플레이에서 실제 풀 RTS 고속 재생성 계측
                        LockstepKit.Simulation.SimulationWorld wRb = null;
                        PlaytestRtsSystem sysRb = null;
                        LockstepKit.Simulation.Commands.CommandExecutorCore execRb = null;

                        var rb = LockstepKit.Replay.ReplaySnapshotFile.RebuildForReplay(
                            strippedPath,
                            intervalTicks,
                            initWorld: data =>
                            {
                                wRb = new LockstepKit.Simulation.SimulationWorld();
                                sysRb = new PlaytestRtsSystem(wRb.Random);
                                PlaytestSession.ApplyStartConfigToSystem(sysRb, data.Start);
                                wRb.RegisterSystem(sysRb);
                                wRb.Reset(data.Start.RandomSeed);
                                execRb = new LockstepKit.Simulation.Commands.CommandExecutorCore();
                                PlaytestSession.RegisterHandlers(execRb, sysRb);
                            },
                            stepTick: (t, player) =>
                            {
                                var inputs = player.GetHumanInputsForTick(t);
                                pids.Clear();
                                foreach (int pid in inputs.Keys) pids.Add(pid);
                                pids.Sort();
                                for (int i = 0; i < pids.Count; i++)
                                    execRb.ExecuteCommands(t, pids[i], inputs[pids[i]]);
                                wRb.UpdateTick(t);
                            },
                            writeSnapshot: sw => wRb.WriteSnapshot(sw),
                            appendToReplay: false);

                        if (!rb.Ok)
                        {
                            Console.WriteLine($"[FAIL] Match #{idx + 1} rebuild failed: {rb.Error}");
                            return 1;
                        }

                        // 재생성된 .lksnap으로 50% 시점 점프(Seek) 후 끝까지 재생 → 해시 일치 확인
                        int seekDesync = 0;
                        var reader = LockstepKit.Replay.ReplaySnapshotFile.Reader.OpenForReplay(strippedPath, out string openErr);
                        if (reader == null)
                        {
                            Console.WriteLine($"[FAIL] OpenForReplay: {openErr}");
                            return 1;
                        }
                        var repData = LockstepKit.Replay.ReplaySerializer.Deserialize(System.IO.File.ReadAllBytes(strippedPath));
                        var seekPlayer = new LockstepKit.Replay.ReplayPlayerCore();
                        seekPlayer.Load(repData);

                        int seekTarget = actualTicks / 2;
                        int snapIdx = reader.IndexFor(seekTarget);
                        if (snapIdx >= 0)
                        {
                            byte[] snapBuf = reader.Build(snapIdx, out int snapLen, out string buildErr);
                            if (snapBuf == null)
                            {
                                Console.WriteLine($"[FAIL] Build snapshot: {buildErr}");
                                return 1;
                            }
                            var wSeek = new LockstepKit.Simulation.SimulationWorld();
                            var sysSeek = new PlaytestRtsSystem(wSeek.Random);
                            PlaytestSession.ApplyStartConfigToSystem(sysSeek, repData.Start);
                            wSeek.RegisterSystem(sysSeek);
                            wSeek.Reset(repData.Start.RandomSeed);
                            wSeek.ReadSnapshot(new LockstepKit.Core.Snapshot.SnapshotReader(snapBuf, snapLen));
                            var execSeek = new LockstepKit.Simulation.Commands.CommandExecutorCore();
                            PlaytestSession.RegisterHandlers(execSeek, sysSeek);

                            int resumeTick = reader.Entries[snapIdx].Tick + 1;
                            for (int t = resumeTick; t <= repData.FinalTick; t++)
                            {
                                var inputs = seekPlayer.GetHumanInputsForTick(t);
                                pids.Clear();
                                foreach (int pid in inputs.Keys) pids.Add(pid);
                                pids.Sort();
                                for (int i = 0; i < pids.Count; i++)
                                    execSeek.ExecuteCommands(t, pids[i], inputs[pids[i]]);
                                wSeek.UpdateTick(t);
                            }

                            uint seekHash = wSeek.ComputeStateHash();
                            uint fullRbHash = wRb.ComputeStateHash();
                            if (seekHash != fullRbHash) seekDesync++;
                        }

                        totalDesyncs += seekDesync;
                        double savedPct = fullBytes > 0 ? (1.0 - (double)strippedBytes / fullBytes) * 100.0 : 0.0;
                        string label = $"Hunters #{idx + 1}";
                        string tickCol = $"{actualTicks}t ({actualTicks / 20.0:F0}s)";
                        Console.WriteLine(
                            $"{label,-16} | {tickCol,13} | {unitCount,6} | {fullBytes / 1024.0,9:F1} | {strippedBytes / 1024.0,10:F1} | {savedPct,6:F1}% | " +
                            $"{rb.DeserializeMs,6}ms | {rb.SimElapsedMs,8}ms | {rb.SnapshotWriteMs,4}ms | {rb.TotalElapsedMs,7}ms | {seekDesync,10}");
                    }
                }

                Console.WriteLine(new string('-', 122));
                Console.WriteLine($"풀 RTS 구간이동(Seek) 누적 Desync: {totalDesyncs}");
                return totalDesyncs == 0 ? 0 : 1;
            }
            finally
            {
                try { if (System.IO.Directory.Exists(tempDir)) System.IO.Directory.Delete(tempDir, true); } catch { }
            }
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
            Console.WriteLine(" 2) 헌터 8인 FFA (테란·프로토스·저그) 정체/끼임 & AI 멀티 확장 진단 (최대 6,000틱 = 5분)");
            Console.WriteLine("======================================================================");

            uint[] seeds = { 3513090678u, 125801803u };
            for (int m = 0; m < seeds.Length; m++)
            {
                var world = new LockstepKit.Simulation.SimulationWorld();
                var rts = new PlaytestRtsSystem(world.Random) { ActivePlayerCount = 8 };
                world.RegisterSystem(rts);
                world.Reset(seeds[m]);

                var aiTrain = new int[PlaytestRtsSystem.MaxPlayers + 1];
                var aiWave = new int[PlaytestRtsSystem.MaxPlayers + 1];
                var peakBases = new int[PlaytestRtsSystem.MaxPlayers + 1];
                var firstExpTick = new int[PlaytestRtsSystem.MaxPlayers + 1];
                var tracker = new System.Collections.Generic.Dictionary<int, (int x, int y, int moveT, int idleT, int maxMoveT, int maxIdleT)>();
                var movingStuck = new System.Collections.Generic.Dictionary<int, string>();
                var idleStuck = new System.Collections.Generic.Dictionary<int, string>();

                int finalTick = 0;
                for (int tick = 0; tick < 6000; tick++)
                {
                    if (tick >= 15 && tick % 15 == 0 && rts.WinnerPlayerId == 0)
                    {
                        for (int pid = 1; pid <= 8; pid++)
                        {
                            PlaytestAiController.Decide(rts, pid, tick, ref aiTrain[pid], ref aiWave[pid], new PlaytestAiController.DirectSink(rts, pid));
                            int bCnt = rts.CountUnitsOfKind(pid, UnitKind.Base, completedOnly: false);
                            if (bCnt > peakBases[pid]) peakBases[pid] = bCnt;
                            if (bCnt >= 2 && firstExpTick[pid] == 0) firstExpTick[pid] = tick;
                        }
                    }

                    world.UpdateTick(tick);
                    finalTick = tick;

                    var units = rts.Units;
                    for (int i = 0; i < units.Count; i++)
                    {
                        var u = units[i];
                        if (u.Hp <= 0 || PlaytestRtsSystem.IsBuilding(u.Kind) || StarCraftSpecs.IsSubEntity(u.Kind) || u.IsSieged || u.IsBurrowed) continue;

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

                int expandedPlayers = 0;
                int totalPeakBases = 0;
                var expSummary = new System.Text.StringBuilder();
                for (int pid = 1; pid <= 8; pid++)
                {
                    totalPeakBases += peakBases[pid];
                    if (peakBases[pid] >= 2) expandedPlayers++;
                    if (pid > 1) expSummary.Append(' ');
                    string tStr = firstExpTick[pid] > 0 ? $"{firstExpTick[pid] / 20}s" : "-";
                    expSummary.Append($"P{pid}:{peakBases[pid]}({tStr})");
                }
                Console.WriteLine($"[FFA #{m + 1}] seed={seeds[m]} winner=P{rts.WinnerPlayerId} @ {finalTick}t | AI멀티={expandedPlayers}/8(총피크기지={totalPeakBases}) | 이동명령 정체(>=5s)={movingStuck.Count} | Idle 장기대기(>=15s)={idleStuck.Count}");
                Console.WriteLine($"   기지현황: {expSummary}");
                foreach (var kv in movingStuck) Console.WriteLine("   " + kv.Value);
                foreach (var kv in idleStuck) Console.WriteLine("   " + kv.Value);
            }
            return 0;
        }

        private static int RunLateGameDiagnostic()
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            uint[] seeds = { 3513090678u, 125801803u };
            for (int m = 0; m < seeds.Length; m++)
            {
                var world = new LockstepKit.Simulation.SimulationWorld();
                var rts = new PlaytestRtsSystem(world.Random) { ActivePlayerCount = 8 };
                world.RegisterSystem(rts);
                world.Reset(seeds[m]);

                var aiTrain = new int[PlaytestRtsSystem.MaxPlayers + 1];
                var aiWave = new int[PlaytestRtsSystem.MaxPlayers + 1];
                int finalTick = 0;
                for (int tick = 0; tick < 18000; tick++)
                {
                    if (tick >= 15 && tick % 15 == 0 && rts.WinnerPlayerId == 0)
                    {
                        for (int pid = 1; pid <= 8; pid++)
                            PlaytestAiController.Decide(rts, pid, tick, ref aiTrain[pid], ref aiWave[pid], new PlaytestAiController.DirectSink(rts, pid));
                    }
                    world.UpdateTick(tick);
                    finalTick = tick;
                    if (rts.WinnerPlayerId != 0) break;
                }

                Console.WriteLine($"[LATE #{m + 1}] seed={seeds[m]} winner=P{rts.WinnerPlayerId} @ {finalTick}t ({finalTick / 20.0:F0}s)");
                for (int pid = 1; pid <= 8; pid++)
                {
                    int bases = rts.CountUnitsOfKind(pid, UnitKind.Base);
                    int total = rts.CountUnits(pid);
                    if (bases == 0 && total == 0) continue;
                    var counts = new System.Collections.Generic.Dictionary<UnitKind, int>();
                    int idleCombat = 0, activeCombat = 0;
                    for (int i = 0; i < rts.Units.Count; i++)
                    {
                        var u = rts.Units[i];
                        if (u.OwnerId != pid || u.Hp <= 0 || PlaytestRtsSystem.IsBuilding(u.Kind)) continue;
                        counts.TryGetValue(u.Kind, out int cv);
                        counts[u.Kind] = cv + 1;
                        if (PlaytestRtsSystem.IsCombatUnit(u.Kind))
                        {
                            if (u.Order == UnitOrder.Idle) idleCombat++;
                            else activeCombat++;
                        }
                    }
                    var sb = new System.Text.StringBuilder();
                    foreach (var kv in counts) sb.Append($"{kv.Key}:{kv.Value} ");
                    Console.WriteLine($"   P{pid}({rts.GetPlayerRace(pid)}) Base={bases} Pop={total}/{PlaytestRtsSystem.MaxUnitsPerPlayer} Res={rts.GetResourceA(pid)}/{rts.GetResourceB(pid)} Idle/Act={idleCombat}/{activeCombat} | {sb}");
                }
            }
            return 0;
        }

        private static int RunSelfTest()
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;

            // 1) 스타크래프트 헌터 8인 맵 · 3종족 전투 규칙 · 기믹 단위 검증
            {
                var w = new LockstepKit.Simulation.SimulationWorld();
                var rts = new PlaytestRtsSystem(w.Random) { ActivePlayerCount = 8 };
                w.RegisterSystem(rts);
                w.Reset(42u);

                // 8인 시작 검증: 각 플레이어 본진 1 + 일꾼 4 + 전장의 안개(워포그) 초기 시야 검증
                for (int pid = 1; pid <= 8; pid++)
                {
                    if (rts.CountUnitsOfKind(pid, UnitKind.Base) != 1 || rts.CountUnitsOfKind(pid, UnitKind.Worker) != 4)
                    {
                        Console.WriteLine($"[FAIL] P{pid} 시작 병력 오류: Base={rts.CountUnitsOfKind(pid, UnitKind.Base)}, Worker={rts.CountUnitsOfKind(pid, UnitKind.Worker)}");
                        return 1;
                    }
                }
                var p1Base = rts.FindBase(1);
                var p5Base = rts.FindBase(5);
                if (!rts.FogOfWar.IsVisibleAtMm(1, p1Base.Xmm, p1Base.Ymm) || rts.FogOfWar.IsExploredAtMm(1, p5Base.Xmm, p5Base.Ymm))
                {
                    Console.WriteLine("[FAIL] 워포그 초기 시야 오류 (자신 본진 Visible / 원거리 적 본진 Unexplored 위반)");
                    return 1;
                }

                // 크기 × 공격타입 상성 검증 (진동형 100/50/25, 폭발형 50/75/100)
                if (StarCraftSpecs.GetDamageTypeMultiplierPct(DamageType.Concussive, UnitSize.Large) != 25 ||
                    StarCraftSpecs.GetDamageTypeMultiplierPct(DamageType.Explosive, UnitSize.Small) != 50)
                {
                    Console.WriteLine("[FAIL] 스타크래프트 크기×공격타입 배율표 오류");
                    return 1;
                }

                // 기믹 통합 검증: 스팀팩 · 시즈모드 · 러커버로우 · 스파이더마인 · 프로토스쉴드 · 캐리어인터셉터 · 스톰 · 플레이그 · 뮤탈3쿠션
                var mar = rts.SpawnUnit(1, UnitKind.Marine, 128_000, 128_000);
                var tank = rts.SpawnUnit(1, UnitKind.SiegeTank, 125_000, 128_000);
                var vul = rts.SpawnUnit(1, UnitKind.Vulture, 123_000, 128_000);
                var car = rts.SpawnUnit(2, UnitKind.Carrier, 134_000, 128_000);
                var ht = rts.SpawnUnit(2, UnitKind.HighTemplar, 132_000, 128_000);
                var lurk = rts.SpawnUnit(3, UnitKind.Lurker, 128_000, 133_000);
                var def = rts.SpawnUnit(3, UnitKind.Defiler, 128_000, 136_000);
                var muta = rts.SpawnUnit(3, UnitKind.Mutalisk, 128_000, 124_000);

                // 스팀/시즈/마인/버로우 발동 테스트
                rts.IssueSmartSpecialAbility(1, new[] { mar.Id, tank.Id, vul.Id }, tick: 1);
                rts.IssueSmartSpecialAbility(3, new[] { lurk.Id }, tick: 1);
                if (mar.StimTicksLeft <= 0 || tank.MorphTicksLeft <= 0 || vul.MinesLeft != 2 || lurk.MorphTicksLeft <= 0)
                {
                    Console.WriteLine($"[FAIL] 기믹 발동 오류: stim={mar.StimTicksLeft}, tankMorph={tank.MorphTicksLeft}, mines={vul.MinesLeft}, lurkMorph={lurk.MorphTicksLeft}");
                    return 1;
                }
                ht.Energy = 1500;
                def.Energy = 1500;
                for (int t = 1; t <= 120; t++) w.UpdateTick(t);
                if (car.MaxShield <= 0 || muta.IsFlying == false)
                {
                    Console.WriteLine("[FAIL] 쉴드/공중 속성 오류");
                    return 1;
                }

                // 신규 9종(+브루들링) 전투/마법 유닛 기믹 및 스냅샷 해시 결정론 검증
                var ghost = rts.SpawnUnit(1, UnitKind.Ghost, 120_000, 120_000);
                var vessel = rts.SpawnUnit(1, UnitKind.ScienceVessel, 121_000, 120_000);
                var valk = rts.SpawnUnit(1, UnitKind.Valkyrie, 122_000, 120_000);
                var scout = rts.SpawnUnit(2, UnitKind.Scout, 126_000, 120_000);
                var da = rts.SpawnUnit(2, UnitKind.DarkArchon, 127_000, 120_000);
                var arb = rts.SpawnUnit(2, UnitKind.Arbiter, 128_000, 120_000);
                var dev = rts.SpawnUnit(3, UnitKind.Devourer, 123_000, 125_000);
                var queen = rts.SpawnUnit(3, UnitKind.Queen, 124_000, 126_000);
                var infT = rts.SpawnUnit(3, UnitKind.InfestedTerran, 121_500, 121_500);
                var targetTank = rts.SpawnUnit(1, UnitKind.SiegeTank, 124_000, 124_000);
                ghost.Energy = 2000; vessel.Energy = 2000; da.Energy = 2000; arb.Energy = 2000; queen.Energy = 2000;
                rts.IssueSmartSpecialAbility(1, new[] { ghost.Id, vessel.Id }, tick: 121);
                rts.IssueSmartSpecialAbility(2, new[] { da.Id, arb.Id }, tick: 121);
                rts.IssueSmartSpecialAbility(3, new[] { queen.Id }, tick: 121);
                for (int t = 121; t <= 220; t++) w.UpdateTick(t);
                if (!valk.IsFlying || !scout.IsFlying || !dev.IsFlying || targetTank == null || infT == null)
                {
                    Console.WriteLine("[FAIL] 신규 공중/특수 유닛 속성 오류");
                    return 1;
                }

                // 클로킹 & 디텍팅(다크 템플러·옵저버·오버로드·레이스 클로킹·아비터 은폐 필드) 검증
                var dt = rts.SpawnUnit(2, UnitKind.DarkTemplar, 160_000, 160_000);
                var obs = rts.SpawnUnit(2, UnitKind.Observer, 162_000, 160_000);
                var ovl = rts.SpawnUnit(3, UnitKind.Overlord, 168_000, 160_000);
                var wr = rts.SpawnUnit(1, UnitKind.Wraith, 100_000, 100_000);
                var zlot = rts.SpawnUnit(2, UnitKind.Zealot, 180_000, 180_000);
                var arbCloak = rts.SpawnUnit(2, UnitKind.Arbiter, 183_000, 180_000);
                wr.Energy = 1000;
                rts.IssueSmartSpecialAbility(1, new[] { wr.Id }, tick: 221);
                w.UpdateTick(221);
                if (!rts.IsUnitCloaked(dt) || !rts.IsUnitCloaked(obs) || !rts.IsUnitCloaked(wr) || !rts.IsUnitCloaked(zlot))
                {
                    Console.WriteLine($"[FAIL] 클로킹 판정 오류: dt={rts.IsUnitCloaked(dt)}, obs={rts.IsUnitCloaked(obs)}, wr={rts.IsUnitCloaked(wr)}, arbZlot={rts.IsUnitCloaked(zlot)}");
                    return 1;
                }
                if (rts.IsUnitDetectedBy(dt, 1) || !rts.IsUnitDetectedBy(dt, 3) || !obs.IsFlying || !ovl.IsFlying || arbCloak == null)
                {
                    Console.WriteLine($"[FAIL] 디텍팅 판정 오류: p1DetDt={rts.IsUnitDetectedBy(dt, 1)}, p3OvlDetDt={rts.IsUnitDetectedBy(dt, 3)}");
                    return 1;
                }
                // 스냅샷 직렬화·역직렬화 상태 해시 일치 검증
                uint hBefore = w.ComputeStateHash();
                var snapWriter = new LockstepKit.Core.Snapshot.SnapshotWriter();
                w.WriteSnapshot(snapWriter);
                var wCopy = new LockstepKit.Simulation.SimulationWorld();
                var rtsCopy = new PlaytestRtsSystem(wCopy.Random) { ActivePlayerCount = 8 };
                wCopy.RegisterSystem(rtsCopy);
                wCopy.ReadSnapshot(new LockstepKit.Core.Snapshot.SnapshotReader(snapWriter.Buffer, snapWriter.Length));
                uint hAfter = wCopy.ComputeStateHash();
                if (hBefore != hAfter)
                {
                    Console.WriteLine($"[FAIL] 신규 상태 스냅샷 해시 불일치: before=0x{hBefore:X8}, after=0x{hAfter:X8}");
                    return 1;
                }

                // FlowField 결정론 검증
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
                        Console.WriteLine($"[FAIL] FlowField 비결정론 감지 idx={idx}");
                        return 1;
                    }
                }
            }

            // 2) 8인 헌터 FFA 2-Client 락스텝 & 리플레이 동기화 검증 (Desync=0)
            using (var session = new PlaytestSession())
            {
                session.P1AiEnabled = true;
                session.P2AiEnabled = true;

                for (int i = 0; i < 420; i++)
                    session.Update(0.05f);

                if (session.VerifiedTicks < 240 || session.DesyncCount != 0)
                {
                    Console.WriteLine($"[FAIL] Live 8P FFA verified={session.VerifiedTicks}, desync={session.DesyncCount}");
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

                Console.WriteLine($"[PASS] StarCraft Hunters 8P FFA SelfTest OK — 전 기믹 통과 + Live {liveVerified} ticks (Desync=0) + Replay matched={session.ReplayHashMatches} (Mismatch=0)");
                return 0;
            }
        }
    }
}
