#if DEBUG
using System;
using System.Collections.Generic;

namespace LockstepKit.Playtest.Balancing
{
    internal enum MatchupBucket : byte
    {
        TvP = 0,
        PvZ = 1,
        ZvT = 2,
        Hunters8PFfa = 3,
    }

    internal struct UnitTelemetryEntry
    {
        public int MatchesPicked;
        public int ProducedUnits;
        public double CostInvested;
        public double ValueGenerated;
        public long RawDamageAndSupport;
        public int Kills;
    }

    /// <summary>
    /// 단일 시뮬레이션 경기 내부에서 발생하는 유닛 생산·피해·처치·지원 가치를 무오버헤드로 집계합니다.
    /// (결정론 RNG나 시뮬레이션 상태를 일절 건드리지 않으므로 상태 해시는 100% 보존됩니다.)
    /// </summary>
    internal sealed class MatchTelemetryCollector
    {
        public const int UnitSlotCount = 52;

        // [playerId, unitKind]
        public readonly int[,] PlayerProduced = new int[PlaytestRtsSystem.MaxPlayers + 1, UnitSlotCount];
        public readonly double[,] PlayerCostInvested = new double[PlaytestRtsSystem.MaxPlayers + 1, UnitSlotCount];
        public readonly double[,] PlayerValueGenerated = new double[PlaytestRtsSystem.MaxPlayers + 1, UnitSlotCount];
        public readonly long[,] PlayerRawImpact = new long[PlaytestRtsSystem.MaxPlayers + 1, UnitSlotCount];
        public readonly int[,] PlayerKills = new int[PlaytestRtsSystem.MaxPlayers + 1, UnitSlotCount];

        public static double GetSingleUnitEconomicValue(UnitKind kind)
        {
            if (StarCraftSpecs.IsSubEntity(kind))
            {
                if (kind == UnitKind.Interceptor) return 25.0;
                if (kind == UnitKind.SpiderMine) return 15.0;
                return 10.0;
            }
            PlaytestRtsSystem.GetUnitCost(kind, out int cA, out int cB);
            double batchCost = cA + cB * 1.5;
            if (StarCraftSpecs.HasCombatSpec(kind))
            {
                int spawnCnt = Math.Max(1, StarCraftSpecs.GetSpec(kind).SpawnCount);
                return batchCost / spawnCnt;
            }
            return batchCost;
        }

        public void RecordUnitProduced(int ownerId, UnitKind kind)
        {
            int k = (int)kind;
            if (ownerId < 1 || ownerId > PlaytestRtsSystem.MaxPlayers || k < 0 || k >= UnitSlotCount) return;
            if (!StarCraftSpecs.IsPlayableCombatUnit(kind)) return;

            PlayerProduced[ownerId, k]++;
            PlayerCostInvested[ownerId, k] += GetSingleUnitEconomicValue(kind);
        }

        public void RecordCombatImpact(int attackerOwnerId, UnitKind creditKind, PlaytestRtsSystem.UnitState victim, int ehpDealt, bool killed)
        {
            if (victim == null || ehpDealt <= 0) return;
            int k = (int)creditKind;
            if (attackerOwnerId < 1 || attackerOwnerId > PlaytestRtsSystem.MaxPlayers || k < 0 || k >= UnitSlotCount) return;
            if (!StarCraftSpecs.IsPlayableCombatUnit(creditKind)) return;
            if (attackerOwnerId == victim.OwnerId) return; // 아군 오폭은 가치 창출에서 제외

            int maxEhp = Math.Max(1, victim.MaxHp + victim.MaxShield);
            double frac = Math.Min(1.0, (double)ehpDealt / maxEhp);
            double victimVal = GetSingleUnitEconomicValue(victim.Kind);

            // 건물 철거 피해는 이미 승기가 기운 뒤 잔여 건물 정리 비중이 크므로 0.45배 가중치로 정규화
            bool isBldg = PlaytestRtsSystem.IsBuilding(victim.Kind);
            double weight = isBldg ? 0.45 : 1.0;

            PlayerValueGenerated[attackerOwnerId, k] += victimVal * frac * weight;
            PlayerRawImpact[attackerOwnerId, k] += ehpDealt;
            if (killed && !isBldg && !StarCraftSpecs.IsSubEntity(victim.Kind))
                PlayerKills[attackerOwnerId, k]++;
        }

        public void RecordSupportImpact(int supporterOwnerId, UnitKind creditKind, PlaytestRtsSystem.UnitState ally, int ehpProtectedOrHealed)
        {
            if (ally == null || ehpProtectedOrHealed <= 0) return;
            int k = (int)creditKind;
            if (supporterOwnerId < 1 || supporterOwnerId > PlaytestRtsSystem.MaxPlayers || k < 0 || k >= UnitSlotCount) return;
            if (!StarCraftSpecs.IsPlayableCombatUnit(creditKind)) return;

            int maxEhp = Math.Max(1, ally.MaxHp + ally.MaxShield);
            double frac = Math.Min(1.0, (double)ehpProtectedOrHealed / maxEhp);
            double allyVal = GetSingleUnitEconomicValue(ally.Kind);

            PlayerValueGenerated[supporterOwnerId, k] += allyVal * frac * 0.90;
            PlayerRawImpact[supporterOwnerId, k] += ehpProtectedOrHealed;
        }

        public void RecordUnitStolen(int casterOwnerId, UnitKind creditKind, PlaytestRtsSystem.UnitState stolen)
        {
            if (stolen == null) return;
            int k = (int)creditKind;
            if (casterOwnerId < 1 || casterOwnerId > PlaytestRtsSystem.MaxPlayers || k < 0 || k >= UnitSlotCount) return;
            if (!StarCraftSpecs.IsPlayableCombatUnit(creditKind)) return;

            double val = GetSingleUnitEconomicValue(stolen.Kind);
            PlayerValueGenerated[casterOwnerId, k] += val * 1.65;
            PlayerRawImpact[casterOwnerId, k] += stolen.Hp + stolen.Shield;
            PlayerKills[casterOwnerId, k]++;
        }
    }

    internal sealed class SingleMatchResult
    {
        public int SpecIndex;
        public MatchupBucket Bucket;
        public bool IsFfa;
        public MapKind Map;
        public uint Seed;
        public int FinalTick;
        public int ActivePlayers;
        public RaceKind[] PlayerRaces;
        public AiPersonaKind[] PlayerPersonas;
        public int EliminationWinnerId; // 0 = 시간만료 판정, -1 = 전멸 무승부, >=1 = 완파 승자
        public double[] PlayerScores;   // 1v1: 합계 1.0 (완파 시 1/0, 판정 시 우세 비율), 8P FFA: 순위 점수 (1위=1.0 .. 8위=0.0)
        public int[] PlayerRanks;       // 1..ActivePlayers (1 = 1위)
        public MatchTelemetryCollector Telemetry;
    }

    internal struct PairwiseMatchupSummary
    {
        public MatchupBucket Bucket;
        public RaceKind RaceA;
        public RaceKind RaceB;
        public int Games;
        public int EliminationGames;
        public double ScoreA;
        public double ScoreB;
        public int ElimWinsA;
        public int ElimWinsB;
        public long TotalTicks;

        public double WinRateA => Games > 0 ? ScoreA / Games : 0.5;
        public double WinRateB => Games > 0 ? ScoreB / Games : 0.5;
        public double AvgSeconds => Games > 0 ? (TotalTicks / (double)Games) / 20.0 : 0.0;
    }

    internal sealed class ArenaEvaluationReport
    {
        public string SpecsHash;
        public int TotalMatches;
        public int Total1v1Matches;
        public int TotalFfaMatches;
        public long ElapsedMs;

        // 0: TvP, 1: PvZ, 2: ZvT
        public readonly PairwiseMatchupSummary[] Pairwise1v1 = new PairwiseMatchupSummary[3];

        // 종족별 1v1 집계 (인덱스 = (int)RaceKind: 0=T, 1=P, 2=Z)
        public readonly int[] Games1v1ByRace = new int[3];
        public readonly double[] Score1v1ByRace = new double[3];

        // 종족별 8P 헌터 FFA 집계
        public readonly int[] FfaEntriesByRace = new int[3];
        public readonly int[] FfaFirstPlaceByRace = new int[3];
        public readonly double[] FfaPlacementScoreSumByRace = new double[3]; // 각 엔트리당 0.0(8위) ~ 1.0(1위)
        public long FfaTotalTicks;
        public int FfaEliminationFinishes;

        // 유닛별 전체 및 매치업별 통계
        public readonly int[] TotalAppearancesByRace = new int[3];
        public readonly double[] TotalCombatCostByRace = new double[3];
        public readonly UnitTelemetryEntry[] UnitTotals = new UnitTelemetryEntry[MatchTelemetryCollector.UnitSlotCount];
        public readonly UnitTelemetryEntry[,] UnitByBucket = new UnitTelemetryEntry[4, MatchTelemetryCollector.UnitSlotCount];
        public double GlobalMeanCombatRoi = 1.0;

        public double Get1v1WinRate(RaceKind r)
        {
            int idx = (int)r;
            return Games1v1ByRace[idx] > 0 ? Score1v1ByRace[idx] / Games1v1ByRace[idx] : 0.5;
        }

        /// <summary>8P FFA 평균 순위 점수 (0.0~1.0, 완전 균형 기대값 = 0.500).</summary>
        public double GetFfaPlacementRate(RaceKind r)
        {
            int idx = (int)r;
            return FfaEntriesByRace[idx] > 0 ? FfaPlacementScoreSumByRace[idx] / FfaEntriesByRace[idx] : 0.5;
        }

        /// <summary>8P FFA 1위 우승 점유율 (3종족 동수 출전 시 완전 균형 기대값 = 0.3333).</summary>
        public double GetFfaFirstPlaceShare(RaceKind r)
        {
            int totalFfa = Math.Max(1, FfaFirstPlaceByRace[0] + FfaFirstPlaceByRace[1] + FfaFirstPlaceByRace[2]);
            if (FfaFirstPlaceByRace[0] + FfaFirstPlaceByRace[1] + FfaFirstPlaceByRace[2] == 0) return 1.0 / 3.0;
            return FfaFirstPlaceByRace[(int)r] / (double)totalFfa;
        }

        /// <summary>
        /// 8P FFA 정규화 밸런스 점수 (0.500 중심: 순위 점수 65% + 1위 점유율 35%).
        /// </summary>
        public double GetFfaNormalized50Score(RaceKind r)
        {
            if (TotalFfaMatches <= 0) return 0.5;
            double placement = GetFfaPlacementRate(r); // 기대값 0.500
            double winShareCentered = 0.5 + (GetFfaFirstPlaceShare(r) - (1.0 / 3.0)) * 0.90;
            winShareCentered = Math.Max(0.0, Math.Min(1.0, winShareCentered));
            return 0.65 * placement + 0.35 * winShareCentered;
        }

        /// <summary>최종 혼합 종족 밸런스 점수 (1v1 70% + 8인 헌터 FFA 30%, 목표 = 0.500).</summary>
        public double GetCombinedBalanceScore(RaceKind r)
        {
            if (TotalFfaMatches <= 0) return Get1v1WinRate(r);
            if (Total1v1Matches <= 0) return GetFfaNormalized50Score(r);
            return 0.70 * Get1v1WinRate(r) + 0.30 * GetFfaNormalized50Score(r);
        }

        public double GetUnitPickRate(UnitKind kind)
        {
            ref readonly var sp = ref StarCraftSpecs.GetSpec(kind);
            int apps = Math.Max(1, TotalAppearancesByRace[(int)sp.Race]);
            return UnitTotals[(int)kind].MatchesPicked / (double)apps;
        }

        public double GetUnitCostShareInRace(UnitKind kind)
        {
            ref readonly var sp = ref StarCraftSpecs.GetSpec(kind);
            double raceCost = TotalCombatCostByRace[(int)sp.Race];
            return raceCost > 1.0 ? UnitTotals[(int)kind].CostInvested / raceCost : 0.0;
        }

        public double GetUnitRawRoi(UnitKind kind)
        {
            ref readonly var e = ref UnitTotals[(int)kind];
            if (e.CostInvested < 1.0) return 0.0;
            return e.ValueGenerated / e.CostInvested;
        }

        public double GetUnitNormalizedRoi(UnitKind kind)
        {
            double raw = GetUnitRawRoi(kind);
            return GlobalMeanCombatRoi > 0.01 ? raw / GlobalMeanCombatRoi : raw;
        }
    }
}
#endif
