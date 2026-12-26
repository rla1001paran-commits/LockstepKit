#if DEBUG
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace LockstepKit.Playtest.Balancing
{
    internal static class BalanceCliRunner
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AttachConsole(int dwProcessId);

        private const int AttachParentProcess = -1;

        public static int Run(string[] args)
        {
            TryEnsureConsoleAttached();

            bool autoMode = Array.IndexOf(args, "--auto-balance") >= 0;
            int rounds = autoMode ? 2 : 4;
            int valRounds = 4;
            int generations = 6;
            double maxDelta = 0.15;
            bool allowCost = Array.IndexOf(args, "--allow-cost") >= 0;
            bool noFfa = Array.IndexOf(args, "--1v1-only") >= 0;
            int maxTicks1v1 = BalanceArena.DefaultMaxTicks1v1;
            int maxTicksFfa = BalanceArena.DefaultMaxTicksFfa;
            uint seed = 20261226u;
            string inPatchPath = null;
            string defaultOutDir = Path.Combine(Path.GetTempPath(), "LockstepKit_Balance");
            string outPatchPath = Path.Combine(defaultOutDir, "balance_patch.json");
            string outReportPath = Path.Combine(defaultOutDir, autoMode ? "auto_balance_report.md" : "sim_balance_report.md");

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if ((a == "--rounds" || a == "--matches") && i + 1 < args.Length && int.TryParse(args[++i], out int r) && r >= 1)
                    rounds = r;
                else if (a == "--val-rounds" && i + 1 < args.Length && int.TryParse(args[++i], out int vr) && vr >= 1)
                    valRounds = vr;
                else if (a == "--generations" && i + 1 < args.Length && int.TryParse(args[++i], out int g) && g >= 1)
                    generations = g;
                else if (a == "--max-delta" && i + 1 < args.Length && double.TryParse(args[++i], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double md) && md > 0.01)
                    maxDelta = md;
                else if (a == "--max-ticks" && i + 1 < args.Length && int.TryParse(args[++i], out int mt) && mt >= 1000)
                { maxTicks1v1 = mt; maxTicksFfa = mt; }
                else if (a == "--seed" && i + 1 < args.Length && uint.TryParse(args[++i], out uint s))
                    seed = s;
                else if (a == "--patch" && i + 1 < args.Length)
                    inPatchPath = args[++i];
                else if (a == "--out-patch" && i + 1 < args.Length)
                    outPatchPath = args[++i];
                else if (a == "--out-report" && i + 1 < args.Length)
                    outReportPath = args[++i];
            }

            if (!autoMode)
                return RunSimDiagnostic(rounds, seed, maxTicks1v1, maxTicksFfa, !noFfa, inPatchPath, outReportPath);

            return RunAutoBalance(rounds, valRounds, generations, maxDelta, allowCost, maxTicks1v1, maxTicksFfa, seed, outPatchPath, outReportPath);
        }

        private static int RunSimDiagnostic(
            int rounds, uint seed, int maxTicks1v1, int maxTicksFfa, bool includeFfa, string inPatchPath, string outReportPath)
        {
            StarCraftSpecs.ResetSpecsToDefault();
            BalancePatchDocument loadedPatch = null;
            if (!string.IsNullOrWhiteSpace(inPatchPath))
            {
                loadedPatch = BalancePatch.LoadFromFile(inPatchPath);
                BalancePatch.ApplyToRuntimeSpecs(loadedPatch, loadedPatch.MaxDeltaRatio, loadedPatch.AllowCostTuning);
            }

            var suite = BalanceArena.BuildSymmetricSuite(rounds, seed, maxTicks1v1, maxTicksFfa, includeFfa);
            Console.WriteLine("================================================================================");
            Console.WriteLine($" LockstepKit Headless 밸런스 시뮬레이터 (--sim-balance)");
            Console.WriteLine($" 스펙 해시: 0x{StarCraftSpecs.ComputeSpecsFingerprint():X8} | 총 {suite.Count}경기 (라운드={rounds}, CPU 코어={Environment.ProcessorCount})");
            if (loadedPatch != null)
                Console.WriteLine($" 적용 패치: {inPatchPath} (조정 유닛 {loadedPatch.Units.Count}종)");
            Console.WriteLine("================================================================================");

            var report = BalanceArena.EvaluateSuite(suite);
            string md = BuildDiagnosticMarkdown(report, loadedPatch);

            SaveTextFile(outReportPath, md);
            Console.WriteLine(md);
            Console.WriteLine($"[저장 완료] 밸런스 진단 리포트: {Path.GetFullPath(outReportPath)}");

            StarCraftSpecs.ResetSpecsToDefault();
            return 0;
        }

        private static int RunAutoBalance(
            int rounds, int valRounds, int generations, double maxDelta, bool allowCost,
            int maxTicks1v1, int maxTicksFfa, uint seed, string outPatchPath, string outReportPath)
        {
            Console.WriteLine("================================================================================");
            Console.WriteLine($" LockstepKit 다세대 자동 밸런싱 튜너 (--auto-balance)");
            Console.WriteLine($" 세대={generations} | 세대당 라운드={rounds} ({rounds * 9}경기) | 홀드아웃 검증 라운드={valRounds} ({valRounds * 9}경기)");
            Console.WriteLine($" 가드레일=±{maxDelta * 100:F0}% | 비용변경={(allowCost ? "허용" : "고정(원작 유지)")} | CPU 코어={Environment.ProcessorCount}");
            Console.WriteLine("================================================================================");

            var opt = new AutoBalanceOptions
            {
                Generations = generations,
                RoundsPerEval = rounds,
                ValidationRounds = valRounds,
                MaxDeltaRatio = maxDelta,
                AllowCostTuning = allowCost,
                MaxTicks1v1 = maxTicks1v1,
                MaxTicksFfa = maxTicksFfa,
                BaseSeed = seed,
            };

            var res = AutoBalancer.Run(opt, line => Console.WriteLine(line));

            BalancePatch.SaveToFile(res.BestPatch, outPatchPath);
            string md = BuildAutoBalanceMarkdown(res, opt, outPatchPath);
            SaveTextFile(outReportPath, md);

            Console.WriteLine();
            Console.WriteLine(md);
            Console.WriteLine($"[저장 완료] 밸런스 패치 JSON : {Path.GetFullPath(outPatchPath)}");
            Console.WriteLine($"[저장 완료] 전/후 비교 리포트: {Path.GetFullPath(outReportPath)}");
            return 0;
        }

        private static string BuildDiagnosticMarkdown(ArenaEvaluationReport rep, BalancePatchDocument patch)
        {
            var sb = new StringBuilder(4096);
            sb.AppendLine($"# LockstepKit 밸런스 시뮬레이션 진단 리포트 (`{rep.SpecsHash}`)");
            sb.AppendLine();
            sb.AppendLine($"- **총 시뮬레이션**: {rep.TotalMatches}경기 (1:1 교차전 {rep.Total1v1Matches}경기 + 8인 헌터 FFA {rep.TotalFfaMatches}경기) · 소요시간 **{rep.ElapsedMs} ms**");
            if (patch != null && patch.Units.Count > 0)
                sb.AppendLine($"- **적용된 패치**: 유닛 {patch.Units.Count}종 스탯 오버라이드 적용");
            sb.AppendLine();

            AppendRaceSummaryTable(sb, rep);
            sb.AppendLine();
            AppendPairwiseTable(sb, rep);
            sb.AppendLine();
            AppendUnitRoiTable(sb, rep);
            return sb.ToString();
        }

        private static string BuildAutoBalanceMarkdown(AutoBalanceResult res, AutoBalanceOptions opt, string patchPath)
        {
            var sb = new StringBuilder(8192);
            var b = res.ValidationBaselineReport;
            var p = res.ValidationPatchedReport;
            double bLoss = AutoBalancer.ComputeObjectiveLoss(b, new BalancePatchDocument());
            double pLoss = AutoBalancer.ComputeObjectiveLoss(p, res.BestPatch);

            sb.AppendLine("# LockstepKit 자동 밸런싱 결과 리포트 (패치 전 vs 패치 후)");
            sb.AppendLine();
            sb.AppendLine($"- **총 탐색 소요 시간**: {res.TotalElapsedMs / 1000.0:F1}초 ({opt.Generations}세대 탐색 + 독립 홀드아웃 {b.TotalMatches}경기 검증)");
            sb.AppendLine($"- **목적 함수(불균형 Loss)**: `{bLoss:F4}` → **`{pLoss:F4}`**");
            sb.AppendLine($"- **스펙 해시**: `{res.BestPatch.BaseSpecsHash}` → **`{res.BestPatch.PatchedSpecsHash}`** (조정 유닛 **{res.BestPatch.Units.Count}종**, 가드레일 ±{opt.MaxDeltaRatio * 100:F0}%)");
            sb.AppendLine($"- **패치 파일**: `{patchPath}` (Debug 플레이테스트 실행 시 `--balance-patch {patchPath}`로 즉시 체험 가능)");
            sb.AppendLine();

            sb.AppendLine("## 1. 종족별 종합 밸런스 전/후 비교 (독립 검증 세트 · 목표 50.0%)");
            sb.AppendLine();
            sb.AppendLine("| 종족 | 패치 전 1:1 | 패치 후 1:1 | 패치 전 8P FFA(순위점수/우승) | 패치 후 8P FFA(순위점수/우승) | **패치 전 종합(7:3)** | **패치 후 종합(7:3)** |");
            sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|");
            foreach (var race in new[] { RaceKind.Terran, RaceKind.Protoss, RaceKind.Zerg })
            {
                int rIdx = (int)race;
                sb.AppendLine(
                    $"| **{StarCraftSpecs.GetRaceKoreanName(race)}** | " +
                    $"{b.Get1v1WinRate(race) * 100:F1}% | **{p.Get1v1WinRate(race) * 100:F1}%** | " +
                    $"{b.GetFfaPlacementRate(race) * 100:F1}% ({b.FfaFirstPlaceByRace[rIdx]}승) | **{p.GetFfaPlacementRate(race) * 100:F1}% ({p.FfaFirstPlaceByRace[rIdx]}승)** | " +
                    $"{b.GetCombinedBalanceScore(race) * 100:F1}% | **{p.GetCombinedBalanceScore(race) * 100:F1}%** |");
            }

            sb.AppendLine();
            sb.AppendLine("## 2. 1:1 상성 매치업 전/후 비교 (목표 50.0% : 50.0%)");
            sb.AppendLine();
            sb.AppendLine("| 매치업 | 경기 수 | 패치 전 승률 (A : B) | **패치 후 승률 (A : B)** | 평균 경기 시간(후) |");
            sb.AppendLine("|---|---:|---:|---:|---:|");
            for (int i = 0; i < 3; i++)
            {
                var bw = b.Pairwise1v1[i];
                var pw = p.Pairwise1v1[i];
                string title = $"{StarCraftSpecs.GetRaceKoreanName(pw.RaceA)} vs {StarCraftSpecs.GetRaceKoreanName(pw.RaceB)}";
                sb.AppendLine(
                    $"| **{title}** | {pw.Games} | " +
                    $"{bw.WinRateA * 100:F1}% : {bw.WinRateB * 100:F1}% | " +
                    $"**{pw.WinRateA * 100:F1}% : {pw.WinRateB * 100:F1}%** | " +
                    $"{pw.AvgSeconds:F0}초 |");
            }

            sb.AppendLine();
            sb.AppendLine("## 3. 제안된 유닛 스탯 패치 상세 (`StarCraftSpecs.cs` 대비)");
            sb.AppendLine();
            if (res.BestPatch.Units.Count == 0)
            {
                sb.AppendLine("- 현재 순정 스펙이 이미 목표 허용 오차 내에 있어 스탯 변경이 필요하지 않습니다.");
            }
            else
            {
                BalancePatch.ApplyToRuntimeSpecs(res.BestPatch, opt.MaxDeltaRatio, opt.AllowCostTuning);
                sb.AppendLine("| 종족 | 유닛 | 변경 항목 (기존 → 패치) | 조정 사유 |");
                sb.AppendLine("|---|---|---|---|");
                foreach (var kind in BalancePatch.AllPlayableCombatUnits)
                {
                    string canonical = BalancePatch.GetCanonicalName(kind);
                    if (!res.BestPatch.Units.TryGetValue(canonical, out var ov) || ov == null) continue;
                    ref readonly var def = ref StarCraftSpecs.GetDefaultSpec(kind);
                    ref readonly var cur = ref StarCraftSpecs.GetSpec(kind);
                    var diffs = new List<string>(6);
                    if (cur.MaxHp != def.MaxHp) diffs.Add($"HP {def.MaxHp}→**{cur.MaxHp}** ({PctStr(def.MaxHp, cur.MaxHp)})");
                    if (cur.MaxShield != def.MaxShield) diffs.Add($"Shield {def.MaxShield}→**{cur.MaxShield}** ({PctStr(def.MaxShield, cur.MaxShield)})");
                    if (cur.GroundDamage != def.GroundDamage)
                    {
                        string extra = kind == UnitKind.SiegeTank ? $" [시즈 {StarCraftSpecs.SiegeDamage}→{StarCraftSpecs.GetEffectiveSiegeDamage()}]" : "";
                        diffs.Add($"지상공격 {def.GroundDamage}→**{cur.GroundDamage}**{extra}");
                    }
                    if (cur.AirDamage != def.AirDamage) diffs.Add($"대공공격 {def.AirDamage}→**{cur.AirDamage}**");
                    if (cur.GroundCooldownTicks != def.GroundCooldownTicks)
                    {
                        string extra = kind == UnitKind.SiegeTank ? $" [시즈쿨 {StarCraftSpecs.SiegeCooldownTicks}→{StarCraftSpecs.GetEffectiveSiegeCooldownTicks()}]" : "";
                        diffs.Add($"지상쿨 {def.GroundCooldownTicks}→**{cur.GroundCooldownTicks}t**{extra}");
                    }
                    if (cur.AirCooldownTicks != def.AirCooldownTicks) diffs.Add($"대공쿨 {def.AirCooldownTicks}→**{cur.AirCooldownTicks}t**");
                    if (cur.TrainTicks != def.TrainTicks) diffs.Add($"생산 {def.TrainTicks}→**{cur.TrainTicks}t** ({PctStr(def.TrainTicks, cur.TrainTicks)})");
                    if (cur.CostA != def.CostA) diffs.Add($"미네랄 {def.CostA}→**{cur.CostA}**");
                    if (cur.CostB != def.CostB) diffs.Add($"가스 {def.CostB}→**{cur.CostB}**");
                    if (kind == UnitKind.Carrier)
                    {
                        ref readonly var icDef = ref StarCraftSpecs.GetDefaultSpec(UnitKind.Interceptor);
                        ref readonly var icCur = ref StarCraftSpecs.GetSpec(UnitKind.Interceptor);
                        if (icCur.GroundDamage != icDef.GroundDamage) diffs.Add($"인터셉터공격 {icDef.GroundDamage}→**{icCur.GroundDamage}**");
                        if (icCur.GroundCooldownTicks != icDef.GroundCooldownTicks) diffs.Add($"인터셉터쿨 {icDef.GroundCooldownTicks}→**{icCur.GroundCooldownTicks}t**");
                    }

                    if (diffs.Count > 0)
                    {
                        sb.AppendLine($"| {StarCraftSpecs.GetRaceKoreanName(def.Race)} | **{def.FullName}** (`{canonical}`) | {string.Join(", ", diffs)} | {ov.Reason} |");
                    }
                }
                StarCraftSpecs.ResetSpecsToDefault();
            }

            sb.AppendLine();
            AppendUnitRoiTable(sb, p, "## 4. 패치 후 유닛별 실전 교환비(ROI) 및 픽률 진단");
            return sb.ToString();
        }

        private static void AppendRaceSummaryTable(StringBuilder sb, ArenaEvaluationReport rep)
        {
            sb.AppendLine("## 1. 종족별 종합 승률 · 점수 (목표: 50.0%)");
            sb.AppendLine();
            sb.AppendLine("| 종족 | 1:1 승률 (70%) | 8P FFA 순위점수 | 8P FFA 1위 우승(점유율) | **종합 밸런스 점수** | 판정 |");
            sb.AppendLine("|---|---:|---:|---:|---:|---|");
            foreach (var race in new[] { RaceKind.Terran, RaceKind.Protoss, RaceKind.Zerg })
            {
                int rIdx = (int)race;
                double comb = rep.GetCombinedBalanceScore(race) * 100.0;
                string status = comb > 53.5 ? "과강세 (너프 검토)" : (comb < 46.5 ? "열세 (버프 검토)" : "적정 균형");
                sb.AppendLine(
                    $"| **{StarCraftSpecs.GetRaceKoreanName(race)}** | " +
                    $"{rep.Get1v1WinRate(race) * 100:F1}% ({rep.Games1v1ByRace[rIdx]}판) | " +
                    $"{rep.GetFfaPlacementRate(race) * 100:F1}% ({rep.FfaEntriesByRace[rIdx]}회) | " +
                    $"{rep.FfaFirstPlaceByRace[rIdx]}승 ({rep.GetFfaFirstPlaceShare(race) * 100:F1}%) | " +
                    $"**{comb:F1}%** | {status} |");
            }
        }

        private static void AppendPairwiseTable(StringBuilder sb, ArenaEvaluationReport rep)
        {
            sb.AppendLine("## 2. 1:1 종족 상성 매치업 상세");
            sb.AppendLine();
            sb.AppendLine("| 매치업 | 경기 수 | 완파 종료 | 승률 (A : B) | 완파 승수 (A : B) | 평균 경기 시간 |");
            sb.AppendLine("|---|---:|---:|---:|---:|---:|");
            for (int i = 0; i < 3; i++)
            {
                var pw = rep.Pairwise1v1[i];
                if (pw.Games == 0) continue;
                string name = $"{StarCraftSpecs.GetRaceKoreanName(pw.RaceA)} vs {StarCraftSpecs.GetRaceKoreanName(pw.RaceB)}";
                sb.AppendLine(
                    $"| **{name}** | {pw.Games} | {pw.EliminationGames}/{pw.Games} | " +
                    $"**{pw.WinRateA * 100:F1}% : {pw.WinRateB * 100:F1}%** | " +
                    $"{pw.ElimWinsA} : {pw.ElimWinsB} | {pw.AvgSeconds:F0}초 |");
            }
        }

        private static void AppendUnitRoiTable(StringBuilder sb, ArenaEvaluationReport rep, string header = "## 3. 유닛별 생산 비중 · 자원 교환비(ROI) 리포트")
        {
            sb.AppendLine(header);
            sb.AppendLine();
            sb.AppendLine("| 종족 | 유닛 | 출전율 | 누적생산 | 종족내 투자비중 | 처치(Kills) | 원시 ROI | **정규화 ROI** | 진단 |");
            sb.AppendLine("|---|---|---:|---:|---:|---:|---:|---:|---|");

            var sorted = new List<UnitKind>(BalancePatch.AllPlayableCombatUnits);
            sorted.Sort((a, b) =>
            {
                int rc = StarCraftSpecs.GetSpec(a).Race.CompareTo(StarCraftSpecs.GetSpec(b).Race);
                if (rc != 0) return rc;
                return rep.UnitTotals[(int)b].CostInvested.CompareTo(rep.UnitTotals[(int)a].CostInvested);
            });

            foreach (var kind in sorted)
            {
                ref readonly var sp = ref StarCraftSpecs.GetSpec(kind);
                ref readonly var e = ref rep.UnitTotals[(int)kind];
                double pick = rep.GetUnitPickRate(kind) * 100.0;
                double share = rep.GetUnitCostShareInRace(kind) * 100.0;
                double rawRoi = rep.GetUnitRawRoi(kind);
                double normRoi = rep.GetUnitNormalizedRoi(kind);

                string tag;
                if (kind == UnitKind.Observer || kind == UnitKind.Overlord)
                    tag = "시야/디텍터";
                else if (e.ProducedUnits < 3)
                    tag = "저빈도/특수";
                else if (normRoi >= 1.35 && share >= 8.0)
                    tag = "고효율 캐리(OP 주의)";
                else if (normRoi >= 1.15)
                    tag = "우수";
                else if (normRoi <= 0.65)
                    tag = "저효율(상향 후보)";
                else
                    tag = "정상";

                sb.AppendLine(
                    $"| {StarCraftSpecs.GetRaceKoreanName(sp.Race)} | **{sp.FullName}** | " +
                    $"{pick:F0}% | {e.ProducedUnits}기 | {share:F1}% | {e.Kills} | " +
                    $"{rawRoi:F2} | **{normRoi:F2}x** | {tag} |");
            }
        }

        private static string PctStr(int before, int after)
        {
            if (before == 0) return "+0%";
            double pct = ((after - before) / (double)before) * 100.0;
            return pct >= 0 ? $"+{pct:F1}%" : $"{pct:F1}%";
        }

        private static void SaveTextFile(string path, string content)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            string full = Path.GetFullPath(path);
            string dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(full, content, Encoding.UTF8);
        }

        private static void TryEnsureConsoleAttached()
        {
            try
            {
                if (!Console.IsOutputRedirected)
                    AttachConsole(AttachParentProcess);
                Console.OutputEncoding = Encoding.UTF8;
            }
            catch
            {
                // 파이프 리다이렉션 또는 콘솔 없는 환경에서는 안전 무시
            }
        }
    }
}
#endif
