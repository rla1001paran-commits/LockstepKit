#if DEBUG
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using LockstepKit.Simulation;

namespace LockstepKit.Playtest.Balancing
{
    internal sealed class ArenaMatchSpec
    {
        public int Index;
        public MatchupBucket Bucket;
        public bool IsFfa;
        public MapKind Map;
        public uint Seed;
        public int MaxTicks;
        public int ActivePlayers;
        public RaceKind[] Races; // 1..ActivePlayers
        public AiPersonaKind[] Personas; // 1..ActivePlayers
    }

    /// <summary>
    /// 멀티코어 병렬 Headless RTS 시뮬레이션 아레나.
    /// - 1:1 대칭 종족 교차전 (TvP / PvZ / ZvT × 진영 스왑 × 페르소나 교차)
    /// - 8인 더 헌터 FFA (3회전 종족 슬롯 순환으로 T:P:Z 참가 수 8:8:8 완벽 균등 보장)
    /// </summary>
    internal static class BalanceArena
    {
        public const int DefaultMaxTicks1v1 = 7200; // 6.0분 (20Hz)
        public const int DefaultMaxTicksFfa = 8400; // 7.0분 (20Hz)

        private static readonly (AiPersonaKind pA, AiPersonaKind pB)[] _personaPairs =
        {
            (AiPersonaKind.Balanced, AiPersonaKind.Balanced),
            (AiPersonaKind.AggressiveRush, AiPersonaKind.MacroExpand),
            (AiPersonaKind.TechAirFocus, AiPersonaKind.HeavyGround),
            (AiPersonaKind.MacroExpand, AiPersonaKind.TechAirFocus),
            (AiPersonaKind.HeavyGround, AiPersonaKind.AggressiveRush),
        };

        public static List<ArenaMatchSpec> BuildSymmetricSuite(
            int rounds,
            uint baseSeed,
            int maxTicks1v1 = DefaultMaxTicks1v1,
            int maxTicksFfa = DefaultMaxTicksFfa,
            bool includeFfa = true)
        {
            rounds = Math.Max(1, rounds);
            var list = new List<ArenaMatchSpec>(rounds * (includeFfa ? 9 : 6));
            int idx = 0;

            (MatchupBucket bucket, RaceKind rA, RaceKind rB)[] pairs =
            {
                (MatchupBucket.TvP, RaceKind.Terran, RaceKind.Protoss),
                (MatchupBucket.PvZ, RaceKind.Protoss, RaceKind.Zerg),
                (MatchupBucket.ZvT, RaceKind.Zerg, RaceKind.Terran),
            };

            for (int r = 0; r < rounds; r++)
            {
                var personaPair = _personaPairs[r % _personaPairs.Length];
                MapKind map1v1 = (r % 3 == 2) ? MapKind.CrossArena4P : MapKind.Hunters8P;
                uint roundSeed = MixSeed(baseSeed, (uint)(r * 7919 + 101));

                // 1) 1:1 종족 교차전 6경기 (각 매치업당 12시/6시 스폰 위치 & 페르소나 완전 대칭 스왑!)
                for (int pIdx = 0; pIdx < pairs.Length; pIdx++)
                {
                    var pr = pairs[pIdx];
                    uint pairSeed = MixSeed(roundSeed, (uint)(pIdx * 104729 + 17));

                    // 정방향: P1 = RaceA(pA), P2 = RaceB(pB)
                    list.Add(Create1v1Spec(idx++, pr.bucket, map1v1, pairSeed, maxTicks1v1,
                        pr.rA, pr.rB, personaPair.pA, personaPair.pB));

                    // 역방향(위치 스왑 + 비대칭 페르소나일 경우 페르소나도 교차 검증): P1 = RaceB(pA), P2 = RaceA(pB)
                    list.Add(Create1v1Spec(idx++, pr.bucket, map1v1, pairSeed ^ 0x9E3779B9u, maxTicks1v1,
                        pr.rB, pr.rA, personaPair.pA, personaPair.pB));
                }

                // 2) 8인 헌터 FFA 3경기 (슬롯 오프셋 0, 1, 2 순환 → 라운드당 각 종족 정확히 8회씩, 모든 스타팅 위치 균등 배정!)
                if (includeFfa)
                {
                    for (int rot = 0; rot < 3; rot++)
                    {
                        uint ffaSeed = MixSeed(roundSeed, (uint)(rot * 65537 + 9001));
                        var races = new RaceKind[PlaytestRtsSystem.MaxPlayers + 1];
                        var personas = new AiPersonaKind[PlaytestRtsSystem.MaxPlayers + 1];
                        for (int pid = 1; pid <= 8; pid++)
                        {
                            races[pid] = (RaceKind)((pid - 1 + rot) % 3);
                            personas[pid] = AiPersonaCatalog.AllPersonas[(pid - 1 + r + rot) % AiPersonaCatalog.AllPersonas.Length];
                        }

                        list.Add(new ArenaMatchSpec
                        {
                            Index = idx++,
                            Bucket = MatchupBucket.Hunters8PFfa,
                            IsFfa = true,
                            Map = MapKind.Hunters8P,
                            Seed = ffaSeed,
                            MaxTicks = maxTicksFfa,
                            ActivePlayers = 8,
                            Races = races,
                            Personas = personas,
                        });
                    }
                }
            }

            return list;
        }

        private static ArenaMatchSpec Create1v1Spec(
            int index, MatchupBucket bucket, MapKind map, uint seed, int maxTicks,
            RaceKind p1Race, RaceKind p2Race, AiPersonaKind p1Persona, AiPersonaKind p2Persona)
        {
            var races = new RaceKind[PlaytestRtsSystem.MaxPlayers + 1];
            var personas = new AiPersonaKind[PlaytestRtsSystem.MaxPlayers + 1];
            races[1] = p1Race;
            races[2] = p2Race;
            personas[1] = p1Persona;
            personas[2] = p2Persona;
            return new ArenaMatchSpec
            {
                Index = index,
                Bucket = bucket,
                IsFfa = false,
                Map = map,
                Seed = seed,
                MaxTicks = maxTicks,
                ActivePlayers = 2,
                Races = races,
                Personas = personas,
            };
        }

        public static ArenaEvaluationReport EvaluateSuite(IReadOnlyList<ArenaMatchSpec> suite, int maxDegreeOfParallelism = 0)
        {
            var sw = Stopwatch.StartNew();
            var results = new SingleMatchResult[suite.Count];
            var parallelOpts = new ParallelOptions
            {
                MaxDegreeOfParallelism = maxDegreeOfParallelism > 0
                    ? maxDegreeOfParallelism
                    : Math.Max(1, Environment.ProcessorCount),
            };

            Parallel.For(0, suite.Count, parallelOpts, i =>
            {
                results[i] = RunSingleHeadlessMatch(suite[i]);
            });

            sw.Stop();
            return AggregateResults(results, sw.ElapsedMilliseconds);
        }

        private static SingleMatchResult RunSingleHeadlessMatch(ArenaMatchSpec spec)
        {
            var world = new SimulationWorld();
            var telemetry = new MatchTelemetryCollector();
            var rts = new PlaytestRtsSystem(world.Random)
            {
                ActivePlayerCount = spec.ActivePlayers,
                SelectedMap = spec.Map,
                SimAiPlayerMask = 0,
                DebugTelemetry = telemetry,
            };

            for (int pid = 1; pid <= spec.ActivePlayers; pid++)
            {
                rts.ConfiguredRaces[pid] = spec.Races[pid];
                rts.ConfiguredTeams[pid] = 0;
            }

            world.RegisterSystem(rts);
            world.Reset(spec.Seed);

            int players = spec.ActivePlayers;
            var aiTrain = new int[PlaytestRtsSystem.MaxPlayers + 1];
            var aiWave = new int[PlaytestRtsSystem.MaxPlayers + 1];
            var sinks = new PlaytestAiController.DirectSink[players + 1];
            var eliminatedAtTick = new int[players + 1];
            for (int pid = 1; pid <= players; pid++)
                sinks[pid] = new PlaytestAiController.DirectSink(rts, pid);

            int finalTick = 0;
            for (int tick = 0; tick < spec.MaxTicks; tick++)
            {
                if (tick >= 15 && tick % 15 == 0 && rts.WinnerPlayerId == 0)
                {
                    for (int pid = 1; pid <= players; pid++)
                    {
                        if (eliminatedAtTick[pid] > 0) continue;
                        PlaytestAiController.Decide(rts, pid, tick, ref aiTrain[pid], ref aiWave[pid], sinks[pid], spec.Personas[pid]);
                    }
                }

                world.UpdateTick(tick);
                finalTick = tick + 1;

                for (int pid = 1; pid <= players; pid++)
                {
                    if (eliminatedAtTick[pid] == 0 && rts.CountUnitsOfKind(pid, UnitKind.Base, completedOnly: false) == 0)
                        eliminatedAtTick[pid] = finalTick;
                }

                if (rts.WinnerPlayerId != 0)
                    break;
            }

            var scores = new double[players + 1];
            var ranks = new int[players + 1];
            var standingPower = new double[players + 1];
            for (int pid = 1; pid <= players; pid++)
                standingPower[pid] = ComputePlayerStandingPower(rts, pid);

            if (!spec.IsFfa)
            {
                // 1:1 승패 및 타임아웃 우세 판정
                if (rts.WinnerPlayerId == 1)
                {
                    scores[1] = 1.0; scores[2] = 0.0;
                    ranks[1] = 1; ranks[2] = 2;
                }
                else if (rts.WinnerPlayerId == 2)
                {
                    scores[1] = 0.0; scores[2] = 1.0;
                    ranks[1] = 2; ranks[2] = 1;
                }
                else if (rts.WinnerPlayerId < 0)
                {
                    scores[1] = 0.5; scores[2] = 0.5;
                    ranks[1] = 1; ranks[2] = 1;
                }
                else
                {
                    double p1 = standingPower[1];
                    double p2 = standingPower[2];
                    double sum = Math.Max(1.0, p1 + p2);
                    double relDiff = (p1 - p2) / sum; // -1..+1
                    if (Math.Abs(relDiff) < 0.08)
                    {
                        scores[1] = 0.5; scores[2] = 0.5;
                        ranks[1] = 1; ranks[2] = 1;
                    }
                    else
                    {
                        // 시간 만료 우세 판정: 완파(1.0)보다는 완화된 0.50 ± 최대 0.42 연속 우세 점수 부여
                        double adv = Math.Max(-0.42, Math.Min(0.42, relDiff * 1.15));
                        scores[1] = 0.5 + adv;
                        scores[2] = 1.0 - scores[1];
                        ranks[1] = p1 >= p2 ? 1 : 2;
                        ranks[2] = p1 >= p2 ? 2 : 1;
                    }
                }
            }
            else
            {
                // 8인 헌터 FFA 순위 산출 (1위=1.000, 2위=6/7 ... 8위=0.000, 평균=0.500)
                var order = new int[players];
                for (int i = 0; i < players; i++) order[i] = i + 1;

                Array.Sort(order, (a, b) =>
                {
                    if (rts.WinnerPlayerId == a && rts.WinnerPlayerId != b) return -1;
                    if (rts.WinnerPlayerId == b && rts.WinnerPlayerId != a) return 1;

                    bool aliveA = eliminatedAtTick[a] == 0;
                    bool aliveB = eliminatedAtTick[b] == 0;
                    if (aliveA != aliveB) return aliveA ? -1 : 1;

                    if (!aliveA)
                    {
                        // 둘 다 탈락한 경우 더 오래 생존한 쪽이 상위 순위
                        int cmpElim = eliminatedAtTick[b].CompareTo(eliminatedAtTick[a]);
                        if (cmpElim != 0) return cmpElim;
                    }

                    int cmpPow = standingPower[b].CompareTo(standingPower[a]);
                    if (cmpPow != 0) return cmpPow;
                    return a.CompareTo(b);
                });

                double denom = Math.Max(1, players - 1);
                for (int rankIdx = 0; rankIdx < players; rankIdx++)
                {
                    int pid = order[rankIdx];
                    ranks[pid] = rankIdx + 1;
                    scores[pid] = (players - 1 - rankIdx) / denom;
                }
            }

            return new SingleMatchResult
            {
                SpecIndex = spec.Index,
                Bucket = spec.Bucket,
                IsFfa = spec.IsFfa,
                Map = spec.Map,
                Seed = spec.Seed,
                FinalTick = finalTick,
                ActivePlayers = players,
                PlayerRaces = spec.Races,
                PlayerPersonas = spec.Personas,
                EliminationWinnerId = rts.WinnerPlayerId,
                PlayerScores = scores,
                PlayerRanks = ranks,
                Telemetry = telemetry,
            };
        }

        private static double ComputePlayerStandingPower(PlaytestRtsSystem rts, int playerId)
        {
            double power = 0.0;
            var units = rts.Units;
            for (int i = 0; i < units.Count; i++)
            {
                var u = units[i];
                if (u.OwnerId != playerId || u.Hp <= 0 || StarCraftSpecs.IsSubEntity(u.Kind)) continue;

                double ehpRatio = Math.Max(0.25, (u.Hp + u.Shield) / (double)Math.Max(1, u.MaxHp + u.MaxShield));
                double val = MatchTelemetryCollector.GetSingleUnitEconomicValue(u.Kind);
                if (u.Kind == UnitKind.Base)
                    power += u.IsUnderConstruction ? 180.0 : 450.0;
                else if (PlaytestRtsSystem.IsBuilding(u.Kind))
                    power += (u.IsUnderConstruction ? 0.35 : 0.70) * val;
                else if (u.Kind == UnitKind.Worker)
                    power += 45.0;
                else
                    power += val * (0.55 + 0.45 * ehpRatio);
            }

            // 업그레이드 및 소량의 보유 자원 반영 (과잉 저축만 한 상태가 병력보다 높게 평가되지 않도록 상한 500 제한)
            var auto = rts.GetPlayerAuto(playerId);
            if (auto != null)
                power += (auto.WeaponLv + auto.ArmorLv) * 140.0;

            double bank = rts.GetResourceA(playerId) + rts.GetResourceB(playerId) * 1.5;
            power += Math.Min(500.0, bank) * 0.20;
            return power;
        }

        private static ArenaEvaluationReport AggregateResults(SingleMatchResult[] results, long elapsedMs)
        {
            var rep = new ArenaEvaluationReport
            {
                SpecsHash = $"0x{StarCraftSpecs.ComputeSpecsFingerprint():X8}",
                TotalMatches = results.Length,
                ElapsedMs = elapsedMs,
            };

            rep.Pairwise1v1[0] = new PairwiseMatchupSummary { Bucket = MatchupBucket.TvP, RaceA = RaceKind.Terran, RaceB = RaceKind.Protoss };
            rep.Pairwise1v1[1] = new PairwiseMatchupSummary { Bucket = MatchupBucket.PvZ, RaceA = RaceKind.Protoss, RaceB = RaceKind.Zerg };
            rep.Pairwise1v1[2] = new PairwiseMatchupSummary { Bucket = MatchupBucket.ZvT, RaceA = RaceKind.Zerg, RaceB = RaceKind.Terran };

            for (int m = 0; m < results.Length; m++)
            {
                var res = results[m];
                if (!res.IsFfa)
                {
                    rep.Total1v1Matches++;
                    int bIdx = (int)res.Bucket;
                    ref var pw = ref rep.Pairwise1v1[bIdx];
                    pw.Games++;
                    pw.TotalTicks += res.FinalTick;
                    if (res.EliminationWinnerId > 0) pw.EliminationGames++;

                    for (int pid = 1; pid <= 2; pid++)
                    {
                        var race = res.PlayerRaces[pid];
                        double sc = res.PlayerScores[pid];
                        rep.Games1v1ByRace[(int)race]++;
                        rep.Score1v1ByRace[(int)race] += sc;

                        if (race == pw.RaceA)
                        {
                            pw.ScoreA += sc;
                            if (res.EliminationWinnerId == pid) pw.ElimWinsA++;
                        }
                        else
                        {
                            pw.ScoreB += sc;
                            if (res.EliminationWinnerId == pid) pw.ElimWinsB++;
                        }
                    }
                }
                else
                {
                    rep.TotalFfaMatches++;
                    rep.FfaTotalTicks += res.FinalTick;
                    if (res.EliminationWinnerId > 0) rep.FfaEliminationFinishes++;

                    for (int pid = 1; pid <= res.ActivePlayers; pid++)
                    {
                        var race = res.PlayerRaces[pid];
                        int rIdx = (int)race;
                        rep.FfaEntriesByRace[rIdx]++;
                        rep.FfaPlacementScoreSumByRace[rIdx] += res.PlayerScores[pid];
                        if (res.PlayerRanks[pid] == 1)
                            rep.FfaFirstPlaceByRace[rIdx]++;
                    }
                }

                // 유닛별 텔레메트리 누적
                int bucketIdx = (int)res.Bucket;
                for (int pid = 1; pid <= res.ActivePlayers; pid++)
                {
                    int rIdx = (int)res.PlayerRaces[pid];
                    rep.TotalAppearancesByRace[rIdx]++;

                    for (int k = 10; k < MatchTelemetryCollector.UnitSlotCount; k++)
                    {
                        var kind = (UnitKind)k;
                        if (!StarCraftSpecs.IsPlayableCombatUnit(kind)) continue;

                        int prod = res.Telemetry.PlayerProduced[pid, k];
                        double cost = res.Telemetry.PlayerCostInvested[pid, k];
                        double val = res.Telemetry.PlayerValueGenerated[pid, k];
                        long raw = res.Telemetry.PlayerRawImpact[pid, k];
                        int kills = res.Telemetry.PlayerKills[pid, k];

                        if (prod == 0 && val <= 0.0 && raw == 0) continue;

                        rep.TotalCombatCostByRace[rIdx] += cost;

                        ref var tot = ref rep.UnitTotals[k];
                        if (prod > 0) tot.MatchesPicked++;
                        tot.ProducedUnits += prod;
                        tot.CostInvested += cost;
                        tot.ValueGenerated += val;
                        tot.RawDamageAndSupport += raw;
                        tot.Kills += kills;

                        ref var bkt = ref rep.UnitByBucket[bucketIdx, k];
                        if (prod > 0) bkt.MatchesPicked++;
                        bkt.ProducedUnits += prod;
                        bkt.CostInvested += cost;
                        bkt.ValueGenerated += val;
                        bkt.RawDamageAndSupport += raw;
                        bkt.Kills += kills;
                    }
                }
            }

            double sumCostAll = 0.0, sumValAll = 0.0;
            foreach (var kind in BalancePatch.AllPlayableCombatUnits)
            {
                ref readonly var e = ref rep.UnitTotals[(int)kind];
                sumCostAll += e.CostInvested;
                sumValAll += e.ValueGenerated;
            }
            rep.GlobalMeanCombatRoi = sumCostAll > 1.0 ? (sumValAll / sumCostAll) : 1.0;

            return rep;
        }

        private static uint MixSeed(uint a, uint b)
        {
            uint x = a ^ (b + 0x9E3779B9u + (a << 6) + (a >> 2));
            x ^= x >> 16;
            x *= 0x7FEB352Du;
            x ^= x >> 15;
            x *= 0x846CA68Bu;
            x ^= x >> 16;
            return x == 0 ? 1u : x;
        }
    }
}
#endif
