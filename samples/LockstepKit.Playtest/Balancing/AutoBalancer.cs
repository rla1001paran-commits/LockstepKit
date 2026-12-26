#if DEBUG
using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace LockstepKit.Playtest.Balancing
{
    internal sealed class AutoBalanceOptions
    {
        public int Generations { get; set; } = 6;
        public int RoundsPerEval { get; set; } = 2;      // 세대 평가당 2라운드 = 18경기 (1v1 12판 + 8P FFA 6판[48엔트리])
        public int ValidationRounds { get; set; } = 4;   // 최종 홀드아웃 검증 4라운드 = 36경기 (1v1 24판 + 8P FFA 12판[96엔트리])
        public double MaxDeltaRatio { get; set; } = 0.15;
        public bool AllowCostTuning { get; set; }
        public int MaxTicks1v1 { get; set; } = BalanceArena.DefaultMaxTicks1v1;
        public int MaxTicksFfa { get; set; } = BalanceArena.DefaultMaxTicksFfa;
        public uint BaseSeed { get; set; } = 20261226u;
    }

    internal sealed class GenerationLogEntry
    {
        public int Generation;
        public string CandidateTag;
        public double Loss;
        public double TerranCombined;
        public double ProtossCombined;
        public double ZergCombined;
        public double TvPRate;
        public double PvZRate;
        public double ZvTRate;
        public int ChangedUnits;
        public bool Accepted;
        public long ElapsedMs;
    }

    internal sealed class AutoBalanceResult
    {
        public BalancePatchDocument BestPatch;
        public ArenaEvaluationReport TrainBaselineReport;
        public ArenaEvaluationReport TrainBestReport;
        public ArenaEvaluationReport ValidationBaselineReport;
        public ArenaEvaluationReport ValidationPatchedReport;
        public readonly List<GenerationLogEntry> History = new List<GenerationLogEntry>();
        public long TotalElapsedMs;
    }

    /// <summary>
    /// 텔레메트리 인과 기여도(Causal ROI Attribution) + 공통 난수(CRN) 기반 다세대 자동 밸런스 탐색기.
    /// - 1:1 교차전(TvP/PvZ/ZvT) 각 50% 수렴 + 8인 헌터 FFA 3종족 균등 수렴(70:30 혼합) 동시 달성
    /// - 종족 개성 보호를 위해 원본 스탯 대비 ±MaxDeltaRatio(기본 ±15%) 가드레일 및 최소 변경 정규화(L2) 적용
    /// </summary>
    internal static class AutoBalancer
    {
        public static double ComputeObjectiveLoss(ArenaEvaluationReport rep, BalancePatchDocument patch)
        {
            // 1) 1:1 상성 가위바위보 방지 손실: TvP, PvZ, ZvT 각각이 50.0%에서 벗어난 제곱합
            double pwLoss = 0.0;
            for (int i = 0; i < 3; i++)
            {
                double diff = rep.Pairwise1v1[i].WinRateA - 0.50;
                pwLoss += diff * diff;
            }

            // 2) 종족 종합 점수(1v1 70% + 8P FFA 30%) 손실
            double combinedLoss = 0.0;
            for (int r = 0; r < 3; r++)
            {
                double diff = rep.GetCombinedBalanceScore((RaceKind)r) - 0.50;
                combinedLoss += diff * diff;
            }

            // 3) 8P 헌터 FFA 단독 편차 손실
            double ffaLoss = 0.0;
            for (int r = 0; r < 3; r++)
            {
                double diff = rep.GetFfaNormalized50Score((RaceKind)r) - 0.50;
                ffaLoss += diff * diff;
            }

            // 4) 단일 유닛 과독점 / 극단적 OP·소외 유닛 페널티
            double unitOutlierLoss = 0.0;
            foreach (var kind in BalancePatch.AllPlayableCombatUnits)
            {
                double costShare = rep.GetUnitCostShareInRace(kind);
                double normRoi = rep.GetUnitNormalizedRoi(kind);
                if (costShare >= 0.08 && normRoi > 1.38)
                {
                    double ex = normRoi - 1.38;
                    unitOutlierLoss += costShare * ex * ex * 0.25;
                }
                if (costShare > 0.52)
                {
                    double mono = costShare - 0.52;
                    unitOutlierLoss += mono * mono * 0.35;
                }
            }

            // 5) 패치 크기 L2 정규화 (동일한 승률 균형이면 원본 브루드워 스탯 변경 폭이 가장 작은 패치 선택)
            double regLoss = BalancePatch.ComputeL2DeviationSquared(patch) * 0.008;

            return combinedLoss * 1.30 + pwLoss * 0.95 + ffaLoss * 0.35 + unitOutlierLoss + regLoss;
        }

        public static AutoBalanceResult Run(AutoBalanceOptions opt, Action<string> progressLog = null)
        {
            var totalSw = Stopwatch.StartNew();
            StarCraftSpecs.ResetSpecsToDefault();
            string baseHash = $"0x{StarCraftSpecs.ComputeSpecsFingerprint():X8}";

            var trainSuite = BalanceArena.BuildSymmetricSuite(
                opt.RoundsPerEval, opt.BaseSeed, opt.MaxTicks1v1, opt.MaxTicksFfa, includeFfa: true);

            progressLog?.Invoke($"[0/{opt.Generations}] 기준선(순정 스펙 {baseHash}) 측정 중... ({trainSuite.Count}경기 병렬 실행)");
            var baselineTrain = BalanceArena.EvaluateSuite(trainSuite);

            var bestPatch = new BalancePatchDocument
            {
                BaseSpecsHash = baseHash,
                PatchedSpecsHash = baseHash,
                MaxDeltaRatio = opt.MaxDeltaRatio,
                AllowCostTuning = opt.AllowCostTuning,
            };
            var bestReport = baselineTrain;
            double bestLoss = ComputeObjectiveLoss(bestReport, bestPatch);

            var result = new AutoBalanceResult
            {
                TrainBaselineReport = baselineTrain,
                TrainBestReport = baselineTrain,
                BestPatch = bestPatch,
            };

            result.History.Add(new GenerationLogEntry
            {
                Generation = 0,
                CandidateTag = "Baseline",
                Loss = bestLoss,
                TerranCombined = bestReport.GetCombinedBalanceScore(RaceKind.Terran),
                ProtossCombined = bestReport.GetCombinedBalanceScore(RaceKind.Protoss),
                ZergCombined = bestReport.GetCombinedBalanceScore(RaceKind.Zerg),
                TvPRate = bestReport.Pairwise1v1[0].WinRateA,
                PvZRate = bestReport.Pairwise1v1[1].WinRateA,
                ZvTRate = bestReport.Pairwise1v1[2].WinRateA,
                ChangedUnits = 0,
                Accepted = true,
                ElapsedMs = baselineTrain.ElapsedMs,
            });

            progressLog?.Invoke(FormatGenStatus(0, "Baseline", bestLoss, bestReport, 0, accepted: true));

            var rng = new Random(unchecked((int)opt.BaseSeed ^ 0x5A17C3));

            for (int gen = 1; gen <= opt.Generations; gen++)
            {
                // 이미 모든 종족 종합 점수 및 1:1 교차전 승률이 48.2% ~ 51.8% 이내에 안착하면 조기 수렴 종료
                if (IsWellBalanced(bestReport))
                {
                    progressLog?.Invoke($"[조기 수렴] 세대 {gen - 1}에서 전 종족 및 1:1 매치업 오차가 ±1.8%p 이내에 도달했습니다.");
                    break;
                }

                double decay = 1.0 - 0.35 * ((gen - 1) / (double)Math.Max(1, opt.Generations));
                var pressures = ComputeUnitPowerPressures(bestReport);

                // 세대당 3종의 상호보완 후보 패치 생성:
                // 1) 인과 기여도 표준 스텝, 2) 1:1 최악 상성 집중 보정 스텝, 3) 확률적 탐색(SPSA 섭동) 스텝
                var candidates = new List<(string tag, BalancePatchDocument doc)>
                {
                    ("CausalStep", BuildCandidateFromPressures(bestPatch, pressures, stepScale: 0.34 * decay, opt, rng, jitter: 0.0)),
                    ("MatchupFocus", BuildCandidateFromPressures(bestPatch, ComputeMatchupFocusedPressures(bestReport, pressures), stepScale: 0.40 * decay, opt, rng, jitter: 0.015)),
                    ("ExploreMut", BuildCandidateFromPressures(bestPatch, pressures, stepScale: 0.28 * decay, opt, rng, jitter: 0.045 * decay)),
                };

                bool improvedThisGen = false;
                for (int c = 0; c < candidates.Count; c++)
                {
                    var (tag, candDoc) = candidates[c];
                    BalancePatch.PruneNoOpOverrides(candDoc, opt.MaxDeltaRatio, opt.AllowCostTuning);
                    BalancePatch.ApplyToRuntimeSpecs(candDoc, opt.MaxDeltaRatio, opt.AllowCostTuning);

                    var rep = BalanceArena.EvaluateSuite(trainSuite);
                    double loss = ComputeObjectiveLoss(rep, candDoc);
                    bool accept = loss + 1e-6 < bestLoss;

                    if (accept)
                    {
                        bestLoss = loss;
                        bestPatch = candDoc.Clone();
                        bestReport = rep;
                        improvedThisGen = true;
                    }

                    result.History.Add(new GenerationLogEntry
                    {
                        Generation = gen,
                        CandidateTag = tag,
                        Loss = loss,
                        TerranCombined = rep.GetCombinedBalanceScore(RaceKind.Terran),
                        ProtossCombined = rep.GetCombinedBalanceScore(RaceKind.Protoss),
                        ZergCombined = rep.GetCombinedBalanceScore(RaceKind.Zerg),
                        TvPRate = rep.Pairwise1v1[0].WinRateA,
                        PvZRate = rep.Pairwise1v1[1].WinRateA,
                        ZvTRate = rep.Pairwise1v1[2].WinRateA,
                        ChangedUnits = candDoc.Units.Count,
                        Accepted = accept,
                        ElapsedMs = rep.ElapsedMs,
                    });

                    progressLog?.Invoke(FormatGenStatus(gen, tag, loss, rep, candDoc.Units.Count, accept));
                }

                if (!improvedThisGen)
                {
                    // 미세 조정 스텝(Half-step) 추가 탐색
                    var fineDoc = BuildCandidateFromPressures(bestPatch, pressures, stepScale: 0.18 * decay, opt, rng, jitter: 0.025);
                    BalancePatch.PruneNoOpOverrides(fineDoc, opt.MaxDeltaRatio, opt.AllowCostTuning);
                    BalancePatch.ApplyToRuntimeSpecs(fineDoc, opt.MaxDeltaRatio, opt.AllowCostTuning);
                    var fineRep = BalanceArena.EvaluateSuite(trainSuite);
                    double fineLoss = ComputeObjectiveLoss(fineRep, fineDoc);
                    bool accept = fineLoss + 1e-6 < bestLoss;
                    if (accept)
                    {
                        bestLoss = fineLoss;
                        bestPatch = fineDoc.Clone();
                        bestReport = fineRep;
                    }
                    result.History.Add(new GenerationLogEntry
                    {
                        Generation = gen,
                        CandidateTag = "FineStep",
                        Loss = fineLoss,
                        TerranCombined = fineRep.GetCombinedBalanceScore(RaceKind.Terran),
                        ProtossCombined = fineRep.GetCombinedBalanceScore(RaceKind.Protoss),
                        ZergCombined = fineRep.GetCombinedBalanceScore(RaceKind.Zerg),
                        TvPRate = fineRep.Pairwise1v1[0].WinRateA,
                        PvZRate = fineRep.Pairwise1v1[1].WinRateA,
                        ZvTRate = fineRep.Pairwise1v1[2].WinRateA,
                        ChangedUnits = fineDoc.Units.Count,
                        Accepted = accept,
                        ElapsedMs = fineRep.ElapsedMs,
                    });
                    progressLog?.Invoke(FormatGenStatus(gen, "FineStep", fineLoss, fineRep, fineDoc.Units.Count, accept));
                }
            }

            // 각 변경 유닛에 대해 데이터 기반 사유(Reason) 자동 기록
            AnnotatePatchReasons(bestPatch, baselineTrain);

            // 독립된 홀드아웃 시드(Holdout Validation Suite)로 순정 vs 최적 패치 공정 비교 검증!
            uint holdoutSeed = opt.BaseSeed ^ 0x27D4EB2Fu;
            var valSuite = BalanceArena.BuildSymmetricSuite(
                opt.ValidationRounds, holdoutSeed, opt.MaxTicks1v1, opt.MaxTicksFfa, includeFfa: true);

            progressLog?.Invoke($"[검증 1/2] 독립 시드({valSuite.Count}경기) 순정(Baseline) 측정 중...");
            StarCraftSpecs.ResetSpecsToDefault();
            var valBase = BalanceArena.EvaluateSuite(valSuite);

            progressLog?.Invoke($"[검증 2/2] 독립 시드({valSuite.Count}경기) 최적 패치({bestPatch.Units.Count}종 조정) 검증 중...");
            BalancePatch.ApplyToRuntimeSpecs(bestPatch, opt.MaxDeltaRatio, opt.AllowCostTuning);
            var valPatched = BalanceArena.EvaluateSuite(valSuite);

            // 만약 홀드아웃 검증에서도 패치가 순정보다 목적함수를 개선(또는 훈련+검증 합산 개선)했는지 확인
            double valBaseLoss = ComputeObjectiveLoss(valBase, new BalancePatchDocument());
            double valPatchLoss = ComputeObjectiveLoss(valPatched, bestPatch);
            bestPatch.GeneratedAtUtc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
            bestPatch.Summary =
                $"Holdout Loss {valBaseLoss:F4} -> {valPatchLoss:F4} | " +
                $"종합(T/P/Z): {valBase.GetCombinedBalanceScore(RaceKind.Terran) * 100:F1}/{valBase.GetCombinedBalanceScore(RaceKind.Protoss) * 100:F1}/{valBase.GetCombinedBalanceScore(RaceKind.Zerg) * 100:F1}% -> " +
                $"{valPatched.GetCombinedBalanceScore(RaceKind.Terran) * 100:F1}/{valPatched.GetCombinedBalanceScore(RaceKind.Protoss) * 100:F1}/{valPatched.GetCombinedBalanceScore(RaceKind.Zerg) * 100:F1}%";

            // 실행 종료 후 기본 스펙으로 안전 복원 (호출자가 원할 때만 재적용)
            StarCraftSpecs.ResetSpecsToDefault();

            totalSw.Stop();
            result.BestPatch = bestPatch;
            result.TrainBestReport = bestReport;
            result.ValidationBaselineReport = valBase;
            result.ValidationPatchedReport = valPatched;
            result.TotalElapsedMs = totalSw.ElapsedMilliseconds;
            return result;
        }

        private static bool IsWellBalanced(ArenaEvaluationReport rep)
        {
            for (int r = 0; r < 3; r++)
                if (Math.Abs(rep.GetCombinedBalanceScore((RaceKind)r) - 0.50) > 0.018) return false;
            for (int i = 0; i < 3; i++)
                if (Math.Abs(rep.Pairwise1v1[i].WinRateA - 0.50) > 0.025) return false;
            return true;
        }

        /// <summary>
        /// 각 전투 유닛별로 필요한 전투력 증감 압력(-1.0 너프 ~ +1.0 버프)을 산출합니다.
        /// </summary>
        private static Dictionary<UnitKind, double> ComputeUnitPowerPressures(ArenaEvaluationReport rep)
        {
            var dict = new Dictionary<UnitKind, double>(40);

            foreach (var kind in BalancePatch.AllPlayableCombatUnits)
            {
                // 디텍터 전용 비전투 유닛(옵저버·오버로드)은 인위적 버프/너프 대상에서 제외
                if (kind == UnitKind.Observer || kind == UnitKind.Overlord) continue;

                ref readonly var sp = ref StarCraftSpecs.GetSpec(kind);
                // 종합 밸런스 점수(7:3)와 순수 1:1 승률을 함께 반영해 FFA 노이즈로 1:1 약세 종족 버프가 누락되지 않도록 보강
                double combExcess = rep.GetCombinedBalanceScore(sp.Race) - 0.50;
                double duelExcess = rep.Get1v1WinRate(sp.Race) - 0.50;
                double raceExcess = 0.55 * combExcess + 0.45 * duelExcess;
                double costShare = rep.GetUnitCostShareInRace(kind);
                double pickRate = rep.GetUnitPickRate(kind);
                double normRoi = rep.GetUnitNormalizedRoi(kind);
                bool hasSample = rep.UnitTotals[(int)kind].ProducedUnits >= 3;

                double pressure = 0.0;

                if (raceExcess > 0.006)
                {
                    // 과승률 종족: 실제 주력으로 쓰이면서 교환비(ROI)가 높은 핵심 캐리 유닛을 집중 너프
                    double weight = Math.Min(1.75, 0.35 + costShare * 3.2) * (hasSample ? Math.Max(0.55, Math.Min(1.75, normRoi)) : 0.25);
                    pressure -= raceExcess * 2.4 * weight;
                }
                else if (raceExcess < -0.006)
                {
                    // 저승률 종족: 주력 코어 병종과 ROI가 부족한 주력 유닛을 확실히 버프
                    bool isCore = costShare >= 0.07 || pickRate >= 0.35 ||
                                  kind == UnitKind.Marine || kind == UnitKind.Goliath || kind == UnitKind.SiegeTank ||
                                  kind == UnitKind.Zealot || kind == UnitKind.Dragoon || kind == UnitKind.DarkTemplar || kind == UnitKind.Archon ||
                                  kind == UnitKind.Zergling || kind == UnitKind.Hydralisk || kind == UnitKind.Lurker || kind == UnitKind.Mutalisk;
                    double deficitBoost = (hasSample && normRoi < 1.05) ? Math.Min(1.6, 1.0 + (1.05 - normRoi) * 0.75) : 0.85;
                    double weight = (isCore ? 1.25 : 0.45) * Math.Min(1.5, 0.65 + costShare * 2.5) * deficitBoost;
                    pressure += (-raceExcess) * 2.4 * weight;
                }

                // 개별 유닛 이상치 보정 (종족 승률과 별개로 특정 유닛이 지나치게 OP이거나 극도로 저효율인 경우)
                if (hasSample && costShare >= 0.10 && normRoi > 1.42)
                    pressure -= (normRoi - 1.42) * 0.22;
                else if (hasSample && costShare >= 0.05 && normRoi < 0.62)
                    pressure += (0.62 - normRoi) * 0.20;

                if (Math.Abs(pressure) >= 0.015)
                    dict[kind] = Math.Max(-0.85, Math.Min(0.85, pressure));
            }

            return dict;
        }

        private static Dictionary<UnitKind, double> ComputeMatchupFocusedPressures(
            ArenaEvaluationReport rep,
            Dictionary<UnitKind, double> basePressures)
        {
            var merged = new Dictionary<UnitKind, double>(basePressures);

            // 가장 불균형한 1:1 매치업 탐색
            int worstIdx = 0;
            double worstAbs = 0.0;
            for (int i = 0; i < 3; i++)
            {
                double d = Math.Abs(rep.Pairwise1v1[i].WinRateA - 0.50);
                if (d > worstAbs) { worstAbs = d; worstIdx = i; }
            }

            if (worstAbs < 0.02) return merged;

            var pw = rep.Pairwise1v1[worstIdx];
            RaceKind winRace = pw.WinRateA > 0.50 ? pw.RaceA : pw.RaceB;
            RaceKind loseRace = pw.WinRateA > 0.50 ? pw.RaceB : pw.RaceA;
            int bIdx = (int)pw.Bucket;

            double winRaceBucketCost = 0.0, loseRaceBucketCost = 0.0;
            foreach (var kind in BalancePatch.AllPlayableCombatUnits)
            {
                var r = StarCraftSpecs.GetSpec(kind).Race;
                if (r == winRace) winRaceBucketCost += rep.UnitByBucket[bIdx, (int)kind].CostInvested;
                else if (r == loseRace) loseRaceBucketCost += rep.UnitByBucket[bIdx, (int)kind].CostInvested;
            }

            foreach (var kind in BalancePatch.AllPlayableCombatUnits)
            {
                if (kind == UnitKind.Observer || kind == UnitKind.Overlord) continue;
                var r = StarCraftSpecs.GetSpec(kind).Race;
                ref readonly var bEntry = ref rep.UnitByBucket[bIdx, (int)kind];
                if (bEntry.ProducedUnits < 2) continue;

                double bRoi = bEntry.CostInvested > 1.0 ? (bEntry.ValueGenerated / bEntry.CostInvested) / Math.Max(0.1, rep.GlobalMeanCombatRoi) : 1.0;
                merged.TryGetValue(kind, out double cur);

                if (r == winRace && winRaceBucketCost > 1.0)
                {
                    double share = bEntry.CostInvested / winRaceBucketCost;
                    cur -= worstAbs * 1.6 * Math.Min(1.5, 0.3 + share * 2.8) * Math.Max(0.6, Math.Min(1.5, bRoi));
                }
                else if (r == loseRace && loseRaceBucketCost > 1.0)
                {
                    double share = bEntry.CostInvested / loseRaceBucketCost;
                    cur += worstAbs * 1.6 * Math.Min(1.5, 0.4 + share * 2.5);
                }

                merged[kind] = Math.Max(-0.90, Math.Min(0.90, cur));
            }

            return merged;
        }

        private static BalancePatchDocument BuildCandidateFromPressures(
            BalancePatchDocument currentBest,
            Dictionary<UnitKind, double> pressures,
            double stepScale,
            AutoBalanceOptions opt,
            Random rng,
            double jitter)
        {
            var next = currentBest.Clone();

            // 압력 절대값 상위 9개 유닛만 선별 조정하여 패치 복잡도 폭증 방지
            var ranked = new List<KeyValuePair<UnitKind, double>>(pressures);
            ranked.Sort((a, b) => Math.Abs(b.Value).CompareTo(Math.Abs(a.Value)));
            int limit = Math.Min(9, ranked.Count);

            for (int i = 0; i < limit; i++)
            {
                var kind = ranked[i].Key;
                double p = ranked[i].Value;
                double delta = p * stepScale;
                if (jitter > 0.0)
                    delta += (rng.NextDouble() * 2.0 - 1.0) * jitter;

                if (Math.Abs(delta) < 0.012) continue;
                ApplyPowerDeltaToUnitOverride(next, kind, delta, opt);
            }

            return next;
        }

        /// <summary>
        /// powerDelta > 0 이면 버프(체력/화력↑, 공격쿨/생산시간↓), powerDelta &lt; 0 이면 너프.
        /// 정수 양자화 오차를 줄이기 위해 공격 쿨타임·체력/쉴드·생산시간에 분산 반영합니다.
        /// </summary>
        private static void ApplyPowerDeltaToUnitOverride(
            BalancePatchDocument doc,
            UnitKind kind,
            double powerDelta,
            AutoBalanceOptions opt)
        {
            ref readonly var def = ref StarCraftSpecs.GetDefaultSpec(kind);
            string key = BalancePatch.GetCanonicalName(kind);
            if (!doc.Units.TryGetValue(key, out var ov) || ov == null)
            {
                ov = new UnitStatOverride();
                doc.Units[key] = ov;
            }

            int curHp = ov.MaxHp ?? def.MaxHp;
            int curSh = ov.MaxShield ?? def.MaxShield;
            int curGDmg = ov.GroundDamage ?? def.GroundDamage;
            int curADmg = ov.AirDamage ?? def.AirDamage;
            int curGCd = ov.GroundCooldownTicks ?? def.GroundCooldownTicks;
            int curACd = ov.AirCooldownTicks ?? def.AirCooldownTicks;
            int curTrain = ov.TrainTicks ?? def.TrainTicks;

            // 1) 내구력 (HP / Shield): powerDelta의 70% 반영
            double hpFactor = 1.0 + powerDelta * 0.70;
            ov.MaxHp = StepInt(curHp, hpFactor, powerDelta > 0, def.MaxHp >= 60 ? 5 : 1);
            if (def.MaxShield > 0)
                ov.MaxShield = StepInt(curSh, hpFactor, powerDelta > 0, def.MaxShield >= 60 ? 5 : 1);

            // 2) 화력 및 공격 속도
            if (kind == UnitKind.Carrier)
            {
                ref readonly var icDef = ref StarCraftSpecs.GetDefaultSpec(UnitKind.Interceptor);
                int curIcCd = ov.InterceptorCooldownTicks ?? icDef.GroundCooldownTicks;
                int curIcDmg = ov.InterceptorDamage ?? icDef.GroundDamage;
                ov.InterceptorCooldownTicks = StepInt(curIcCd, 1.0 - powerDelta * 0.65, powerDelta < 0, 1);
                if (Math.Abs(powerDelta) >= 0.06)
                    ov.InterceptorDamage = StepInt(curIcDmg, 1.0 + powerDelta * 0.50, powerDelta > 0, 1);
            }
            else if (!def.IsSuicide)
            {
                if (def.GroundCooldownTicks > 0)
                    ov.GroundCooldownTicks = StepInt(curGCd, 1.0 - powerDelta * 0.65, powerDelta < 0, 1);
                if (def.AirCooldownTicks > 0)
                    ov.AirCooldownTicks = StepInt(curACd, 1.0 - powerDelta * 0.65, powerDelta < 0, 1);

                if (def.GroundDamage >= 12)
                    ov.GroundDamage = StepInt(curGDmg, 1.0 + powerDelta * 0.55, powerDelta > 0, 1);
                if (def.AirDamage >= 12)
                    ov.AirDamage = StepInt(curADmg, 1.0 + powerDelta * 0.55, powerDelta > 0, 1);
            }

            // 3) 생산 시간 (TrainTicks): powerDelta의 50% 역방향 반영
            ov.TrainTicks = StepInt(curTrain, 1.0 - powerDelta * 0.50, powerDelta < 0, 5);

            // 4) 옵션: 자원 비용 튜닝 허용 시
            if (opt.AllowCostTuning && Math.Abs(powerDelta) >= 0.06)
            {
                if (def.CostA >= 75)
                    ov.CostA = StepInt(ov.CostA ?? def.CostA, 1.0 - powerDelta * 0.35, powerDelta < 0, 5);
                if (def.CostB >= 75)
                    ov.CostB = StepInt(ov.CostB ?? def.CostB, 1.0 - powerDelta * 0.35, powerDelta < 0, 5);
            }
        }

        private static int StepInt(int current, double factor, bool wantIncrease, int step)
        {
            int target = (int)Math.Round(current * factor);
            if (target == current)
            {
                if (wantIncrease && factor > 1.015) target = current + step;
                else if (!wantIncrease && factor < 0.985) target = Math.Max(step, current - step);
            }
            return target;
        }

        private static void AnnotatePatchReasons(BalancePatchDocument patch, ArenaEvaluationReport baseRep)
        {
            BalancePatch.ApplyToRuntimeSpecs(patch, patch.MaxDeltaRatio, patch.AllowCostTuning);
            foreach (var kv in patch.Units)
            {
                if (!BalancePatch.TryParseUnitKind(kv.Key, out var kind)) continue;
                ref readonly var def = ref StarCraftSpecs.GetDefaultSpec(kind);
                ref readonly var cur = ref StarCraftSpecs.GetSpec(kind);

                double raceScore = baseRep.GetCombinedBalanceScore(def.Race) * 100.0;
                double normRoi = baseRep.GetUnitNormalizedRoi(kind);
                double share = baseRep.GetUnitCostShareInRace(kind) * 100.0;

                bool isBuff = (cur.MaxHp + cur.MaxShield > def.MaxHp + def.MaxShield)
                           || (cur.GroundCooldownTicks > 0 && cur.GroundCooldownTicks < def.GroundCooldownTicks)
                           || (cur.GroundDamage > def.GroundDamage)
                           || (cur.TrainTicks < def.TrainTicks);

                string dir = isBuff ? "버프" : "너프";
                kv.Value.Reason =
                    $"기준선 {StarCraftSpecs.GetRaceKoreanName(def.Race)} 종합점수 {raceScore:F1}%, " +
                    $"종족 내 투자비중 {share:F1}%, 정규화 교환비(ROI) {normRoi:F2}x → 밸런스 수렴 {dir}";
            }
            StarCraftSpecs.ResetSpecsToDefault();
        }

        private static string FormatGenStatus(int gen, string tag, double loss, ArenaEvaluationReport rep, int changedUnits, bool accepted)
        {
            string mark = accepted ? "★채택" : "  유지";
            return $"[Gen {gen,2} | {tag,-12}] {mark} | Loss={loss:F4} | " +
                   $"종합(T/P/Z)={rep.GetCombinedBalanceScore(RaceKind.Terran) * 100:F1}/{rep.GetCombinedBalanceScore(RaceKind.Protoss) * 100:F1}/{rep.GetCombinedBalanceScore(RaceKind.Zerg) * 100:F1}% | " +
                   $"1v1(TvP={rep.Pairwise1v1[0].WinRateA * 100:F1}% PvZ={rep.Pairwise1v1[1].WinRateA * 100:F1}% ZvT={rep.Pairwise1v1[2].WinRateA * 100:F1}%) | " +
                   $"조정유닛={changedUnits}종 ({rep.ElapsedMs}ms)";
        }
    }
}
#endif
