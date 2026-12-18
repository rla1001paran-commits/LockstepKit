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

                    for (int step = 0; step < maxTicksPerMatch; step++)
                    {
                        session.Update(0.05f);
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
                        $"실행={liveMs}ms+리플레이={replayMs}ms");
                }
            }

            Console.WriteLine("----------------------------------------------------------------------");
            Console.WriteLine($"합계: {matchCount}판 완료 (P1 {p1Wins}승 / P2 {p2Wins}승 / 무 {draws}) | 총 검증 틱: {totalTicksAll} | 총 Desync: {totalDesyncsAll} | 리플레이 불일치: {totalReplayMismatches} (일치 {totalReplayMatches})");
            return (totalDesyncsAll == 0 && totalReplayMismatches == 0) ? 0 : 1;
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
