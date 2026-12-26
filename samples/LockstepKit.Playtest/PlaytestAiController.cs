using System;
using System.Collections.Generic;
using LockstepKit.Simulation.Commands;

namespace LockstepKit.Playtest
{
    /// <summary>
    /// 8인 FFA '더 헌터' · 3종족(테란·프로토스·저그) 스타크래프트 풀유닛 ·
    /// 상대 병력 수/조합 분석 카운터 생산 · 본진/앞마당/3~4멀티 확장 · 극후반 인구 상한 총공격 대응 결정론적 RTS AI 컨트롤러.
    /// </summary>
    public static class PlaytestAiController
    {
        public interface ICommandSink
        {
            void Gather(int[] unitIds, int resourceNodeId);
            void Build(int[] unitIds, UnitKind buildingKind, int xMm, int yMm);
            void Train(UnitKind unitKind);
            void AttackMove(int[] unitIds, int xMm, int yMm);
            void Heal(int[] unitIds);
            void AutoConstructAssist(int buildingId);
            void Research(ResearchKind kind);
        }

        public sealed class CollectorSink : ICommandSink
        {
            private readonly CommandCollectorCore _collector;
            public CollectorSink(CommandCollectorCore collector) => _collector = collector;

            public void Gather(int[] unitIds, int resourceNodeId)
            {
                _collector.SetSelectedUnits(unitIds);
                _collector.AddCommand(new GatherCommand { ResourceNodeId = resourceNodeId });
            }

            public void Build(int[] unitIds, UnitKind buildingKind, int xMm, int yMm)
            {
                _collector.SetSelectedUnits(unitIds ?? Array.Empty<int>());
                _collector.AddCommand(new BuildCommand { BuildingTypeId = (int)buildingKind, GridX = xMm, GridY = yMm });
            }

            public void Train(UnitKind unitKind)
            {
                _collector.AddCommand(new TrainCommand { BuildingId = 0, UnitTypeId = (int)unitKind });
            }

            public void AttackMove(int[] unitIds, int xMm, int yMm)
            {
                _collector.SetSelectedUnits(unitIds);
                _collector.AddAttackMoveCommand(xMm, yMm);
            }

            public void Heal(int[] unitIds)
            {
                _collector.SetSelectedUnits(unitIds);
                _collector.AddCustomCommand(1, Array.Empty<byte>());
            }

            public void AutoConstructAssist(int buildingId)
            {
                _collector.AddCustomCommand(6, BitConverter.GetBytes(buildingId));
            }

            public void Research(ResearchKind kind)
            {
                _collector.AddCustomCommand(8, new byte[] { 0, (byte)kind });
            }
        }

        public sealed class DirectSink : ICommandSink
        {
            private readonly PlaytestRtsSystem _rts;
            private readonly int _playerId;
            public DirectSink(PlaytestRtsSystem rts, int playerId) { _rts = rts; _playerId = playerId; }

            public void Gather(int[] unitIds, int resourceNodeId) => _rts.IssueGather(_playerId, unitIds, resourceNodeId);
            public void Build(int[] unitIds, UnitKind buildingKind, int xMm, int yMm) => _rts.IssueBuild(_playerId, unitIds, (int)buildingKind, xMm, yMm);
            public void Train(UnitKind unitKind) => _rts.IssueTrain(_playerId, (int)unitKind);
            public void AttackMove(int[] unitIds, int xMm, int yMm) => _rts.IssueMove(_playerId, unitIds, xMm, yMm, attackMove: true);
            public void Heal(int[] unitIds) => _rts.IssueHealAbility(_playerId, unitIds);
            public void AutoConstructAssist(int buildingId) => _rts.IssueAutoConstructAssist(_playerId, buildingId);
            public void Research(ResearchKind kind) => _rts.IssueResearchAction(_playerId, new byte[] { 0, (byte)kind });
        }

        private struct EnemyIntel
        {
            public int AlivePlayerCount;
            public int RivalPlayerId;
            public int EnemyCombatTotal;
            public int EnemyAir;
            public int EnemyGround;
            public int EnemySmall;
            public int EnemyLarge;
            public int EnemyCloakThreat;
        }

#if DEBUG
        [ThreadStatic]
        private static Balancing.AiPersonaProfile _debugPersona;

        internal static void Decide(
            PlaytestRtsSystem rts,
            int playerId,
            int tick,
            ref int trainIndex,
            ref int waveCounter,
            ICommandSink sink,
            Balancing.AiPersonaKind persona)
        {
            var prev = _debugPersona;
            _debugPersona = Balancing.AiPersonaCatalog.Get(persona);
            try
            {
                Decide(rts, playerId, tick, ref trainIndex, ref waveCounter, sink);
            }
            finally
            {
                _debugPersona = prev;
            }
        }
#endif

        public static void Decide(
            PlaytestRtsSystem rts,
            int playerId,
            int tick,
            ref int trainIndex,
            ref int waveCounter,
            ICommandSink sink)
        {
            int resA = rts.GetResourceA(playerId);
            int resB = rts.GetResourceB(playerId);
            var race = rts.GetPlayerRace(playerId);

            var myBases = new List<PlaytestRtsSystem.UnitState>(4);
            var readyBases = new List<PlaytestRtsSystem.UnitState>(4);
            int combatCount = 0;
            int myAntiAir = 0;
            int myAntiGround = 0;
            for (int i = 0; i < rts.Units.Count; i++)
            {
                var u = rts.Units[i];
                if (u.OwnerId != playerId || u.Hp <= 0) continue;
                if (u.Kind == UnitKind.Base)
                {
                    myBases.Add(u);
                    if (!u.IsUnderConstruction) readyBases.Add(u);
                }
                else if (PlaytestRtsSystem.IsCombatUnit(u.Kind))
                {
                    combatCount++;
                    if (UnitCanHitAir(u.Kind)) myAntiAir++;
                    if (UnitCanHitGround(u.Kind)) myAntiGround++;
                }
            }
            var primaryBase = readyBases.Count > 0 ? readyBases[0] : (myBases.Count > 0 ? myBases[0] : null);
            if (primaryBase == null) return;

            // 상대 진영 병력 수 & 조합(공중/지상/소형/대형) 측정
            var intel = GatherEnemyIntel(rts, playerId, primaryBase, myBases);
            bool outnumbered = intel.EnemyCombatTotal >= combatCount + 4 && tick >= 1200;

            // 본진/멀티 주변 적 위협 감지 (공격 가능한 위협 우선)
            PlaytestRtsSystem.UnitState baseThreat = FindBaseThreat(rts, playerId, myBases, 28_000L, myAntiAir > 0);

            // ── 0-A) 건설 중 일꾼이 사망한 미완성 건물 복구 ──
            if (tick % 30 == 0)
            {
                for (int i = 0; i < rts.Units.Count; i++)
                {
                    var b = rts.Units[i];
                    if (b.OwnerId != playerId || b.Hp <= 0 || !PlaytestRtsSystem.IsBuilding(b.Kind) || !b.IsUnderConstruction) continue;
                    bool hasBuilder = false;
                    for (int j = 0; j < rts.Units.Count; j++)
                    {
                        var w = rts.Units[j];
                        if (w.OwnerId == playerId && w.Hp > 0 && w.Kind == UnitKind.Worker &&
                            w.Order == UnitOrder.Construct && w.TargetUnitId == b.Id)
                        { hasBuilder = true; break; }
                    }
                    if (!hasBuilder)
                    {
                        sink.AutoConstructAssist(b.Id);
                        break;
                    }
                }
            }

            // ── 0-B) 일꾼 미네랄/가스 동적 균형 배치 & 완공 멀티로 일꾼 분산 이주 ──
            int workers = rts.CountUnitsOfKind(playerId, UnitKind.Worker);
            int aWorkers = rts.CountWorkersByResourceType(playerId, ResourceType.TypeA);
            int bWorkers = rts.CountWorkersByResourceType(playerId, ResourceType.TypeB);

            int desiredB;
            if (workers < 6)
            {
                desiredB = 0;
            }
            else if (resB >= 300 && resB > resA * 2)
            {
                // 가스 과잉 & 미네랄 부족 시 가스 일꾼을 미네랄로 즉각 전환!
                desiredB = 0;
            }
            else if (resB >= 500 && resB > resA + 200)
            {
                desiredB = 1;
            }
            else if (resA >= 450 && resB < 300)
            {
                // 미네랄 과잉 & 가스 부족 시(러커·가디언·디바우러·캐리어 등 고급 병종 저축) 가스 일꾼 대폭 증원!
                desiredB = Math.Min(readyBases.Count * 5, Math.Max(2, (workers * 48) / 100));
            }
            else
            {
                desiredB = Math.Min(readyBases.Count * 4, Math.Max(1, (workers * 34) / 100));
                if (resB < 140 && resA >= 200) desiredB = Math.Min(workers - 3, desiredB + 2);
            }
#if DEBUG
            if (_debugPersona.Active && workers >= 7 && _debugPersona.GasWorkerDelta != 0)
                desiredB = Math.Max(0, Math.Min(workers - 3, desiredB + _debugPersona.GasWorkerDelta));
#endif

            for (int i = 0; i < rts.Units.Count; i++)
            {
                var u = rts.Units[i];
                if (u.OwnerId != playerId || u.Hp <= 0 || u.Kind != UnitKind.Worker || u.Order != UnitOrder.Idle) continue;
                var nearBase = rts.FindNearestBase(playerId, u.Xmm, u.Ymm, completedOnly: true) ?? primaryBase;
                var wantResType = (bWorkers < desiredB) ? ResourceType.TypeB : ResourceType.TypeA;
                var rn = rts.FindBestResourceNode(nearBase.Xmm, nearBase.Ymm, wantResType, 400_000, playerId, u.Id)
                      ?? rts.FindBestResourceNode(nearBase.Xmm, nearBase.Ymm, null, 400_000, playerId, u.Id);
                if (rn != null)
                {
                    sink.Gather(new[] { u.Id }, rn.Id);
                    if (rn.Type == ResourceType.TypeB) bWorkers++;
                    else aWorkers++;
                }
            }

            if (tick % 45 == 0 && workers >= 6)
            {
                bool transferred = false;

                // 완공된 멀티 기지(2·3·4멀티)로 포화 본진의 여유 일꾼 분산 이주
                if (readyBases.Count >= 2 && workers >= 8)
                {
                    PlaytestRtsSystem.UnitState underSat = null;
                    int minW = int.MaxValue;
                    PlaytestRtsSystem.UnitState overSat = null;
                    int maxW = -1;
                    for (int bi = 0; bi < readyBases.Count; bi++)
                    {
                        var b = readyBases[bi];
                        int nw = rts.CountNearbyWorkers(playerId, b.Xmm, b.Ymm, 22_000);
                        if (nw < minW) { minW = nw; underSat = b; }
                        if (nw > maxW) { maxW = nw; overSat = b; }
                    }

                    if (underSat != null && overSat != null && underSat.Id != overSat.Id && minW < 6 && maxW >= minW + 2)
                    {
                        var migrant = FindTransferableWorkerNearBase(rts, playerId, overSat.Xmm, overSat.Ymm, 22_000);
                        if (migrant != null)
                        {
                            var wantType = (bWorkers < desiredB && minW >= 2) ? ResourceType.TypeB : ResourceType.TypeA;
                            var expNode = rts.FindBestResourceNode(underSat.Xmm, underSat.Ymm, wantType, 28_000, playerId, migrant.Id, 26_000)
                                       ?? rts.FindBestResourceNode(underSat.Xmm, underSat.Ymm, null, 28_000, playerId, migrant.Id, 26_000);
                            if (expNode != null)
                            {
                                sink.Gather(new[] { migrant.Id }, expNode.Id);
                                transferred = true;
                            }
                        }
                    }
                }

                if (!transferred)
                {
                    if (bWorkers < desiredB && aWorkers > 4)
                    {
                        var cand = FindReassignableWorker(rts, playerId, ResourceType.TypeA);
                        if (cand != null)
                        {
                            var nearBase = rts.FindNearestBase(playerId, cand.Xmm, cand.Ymm, completedOnly: true) ?? primaryBase;
                            var bNode = rts.FindBestResourceNode(nearBase.Xmm, nearBase.Ymm, ResourceType.TypeB, 400_000, playerId, cand.Id);
                            if (bNode != null) { sink.Gather(new[] { cand.Id }, bNode.Id); aWorkers--; bWorkers++; }
                        }
                    }
                    else if (bWorkers > desiredB && bWorkers > 0)
                    {
                        var cand = FindReassignableWorker(rts, playerId, ResourceType.TypeB);
                        if (cand != null)
                        {
                            var nearBase = rts.FindNearestBase(playerId, cand.Xmm, cand.Ymm, completedOnly: true) ?? primaryBase;
                            var aNode = rts.FindBestResourceNode(nearBase.Xmm, nearBase.Ymm, ResourceType.TypeA, 400_000, playerId, cand.Id);
                            if (aNode != null) { sink.Gather(new[] { cand.Id }, aNode.Id); bWorkers--; aWorkers++; }
                        }
                    }
                }
            }

            // ── 1) 테크 건물 · 스타식 본진/앞마당/3~4멀티 능동 확장 매크로 ──
            int totalPop = rts.CountUnitsIncludingQueued(playerId);
            int workersWithQueue = rts.CountUnitsOfKindIncludingQueued(playerId, UnitKind.Worker);
            int totalBases = myBases.Count;
            int totalBks = rts.CountUnitsOfKind(playerId, UnitKind.Barracks, completedOnly: false);
            int totalFac = rts.CountUnitsOfKind(playerId, UnitKind.Factory, completedOnly: false);
            int totalAir = rts.CountUnitsOfKind(playerId, UnitKind.Starport, completedOnly: false);
            int totalTur = rts.CountUnitsOfKind(playerId, UnitKind.Turret, completedOnly: false);
            int targetWorkers = Math.Min(PlaytestRtsSystem.MaxWorkersPerPlayer, Math.Max(9, totalBases * 9));
#if DEBUG
            if (_debugPersona.Active && _debugPersona.WorkersPerBaseDelta != 0)
                targetWorkers = Math.Min(PlaytestRtsSystem.MaxWorkersPerPlayer, Math.Max(7, totalBases * (9 + _debugPersona.WorkersPerBaseDelta)));
#endif

            PlaytestRtsSystem.GetUnitCost(UnitKind.Worker, out int wA, out int wB);
            PlaytestRtsSystem.GetUnitCost(UnitKind.Barracks, out int bksA, out int bksB);
            PlaytestRtsSystem.GetUnitCost(UnitKind.Factory, out int facA, out int facB);
            PlaytestRtsSystem.GetUnitCost(UnitKind.Starport, out int airA, out int airB);
            PlaytestRtsSystem.GetUnitCost(UnitKind.Turret, out int turA, out int turB);
            PlaytestRtsSystem.GetUnitCost(UnitKind.Base, out int expA, out int expB);

            int natCombatMin = 3, natTickMin = 1350, thirdTickMin = 3800, facTickMin = 1900, airTickMin = 2400;
#if DEBUG
            if (_debugPersona.Active)
            {
                natCombatMin = _debugPersona.NaturalMinCombat;
                natTickMin = _debugPersona.NaturalFallbackTick;
                thirdTickMin = _debugPersona.ThirdFallbackTick;
                facTickMin = _debugPersona.FactoryTick;
                airTickMin = _debugPersona.StarportTick;
            }
#endif

            // 앞마당(2멀티) · 3멀티 · 4멀티 확장 타이밍 판단 (병력 열세 시 3~4멀티 저축 보류하고 병력 증산!)
            bool wantNatural = totalBases < 2 && totalBks >= 1 && workersWithQueue >= 7 &&
                               (combatCount >= natCombatMin || tick >= natTickMin) && baseThreat == null;
            bool wantThird = totalBases == 2 && readyBases.Count >= 2 && totalFac >= 1 && workersWithQueue >= 13 &&
                             (combatCount >= 6 || tick >= thirdTickMin) && !outnumbered && baseThreat == null;
            bool wantFourth = totalBases == 3 && readyBases.Count >= 3 && tick >= 7200 &&
                              combatCount >= 12 && !outnumbered && baseThreat == null && resA >= expA;

            bool hasSafeExpSite = false;
            int expX = 0, expY = 0;
            if (wantNatural || wantThird || wantFourth)
                hasSafeExpSite = TryFindExpansionSite(rts, playerId, primaryBase.Xmm, primaryBase.Ymm, out expX, out expY);

            // 400M 저축 모드: 안전한 멀티 자리가 있고 방어 위협이 없으면 멀티 본진 우선 건설
            bool savingForExpansion = (wantNatural || wantThird) && hasSafeExpSite && resA < expA;
            bool builtMacro = false;

            if (hasSafeExpSite && resA >= expA)
            {
                sink.Build(Array.Empty<int>(), UnitKind.Base, expX, expY);
                resA -= expA;
                builtMacro = true;
                savingForExpansion = false;
            }
            else if (workersWithQueue < 6 && resA >= wA && rts.HasProducerWithCapacity(playerId, UnitKind.Base, maxQueue: 2))
            {
                sink.Train(UnitKind.Worker); resA -= wA; builtMacro = true;
            }
            else if (totalBks == 0 && resA >= bksA && resB >= bksB)
            {
                if (TryFindBuildSpot(rts, primaryBase, UnitKind.Barracks, out int bx, out int by))
                { sink.Build(Array.Empty<int>(), UnitKind.Barracks, bx, by); resA -= bksA; resB -= bksB; builtMacro = true; }
            }
            else if (workersWithQueue < 8 && !savingForExpansion && resA >= wA && rts.HasProducerWithCapacity(playerId, UnitKind.Base, maxQueue: 2))
            {
                sink.Train(UnitKind.Worker); resA -= wA; builtMacro = true;
            }
            else if (!savingForExpansion && totalBks >= 1 && totalFac == 0 && (totalBases >= 2 || tick >= facTickMin) && resA >= facA && resB >= facB)
            {
                if (TryFindBuildSpot(rts, primaryBase, UnitKind.Factory, out int fx, out int fy))
                { sink.Build(Array.Empty<int>(), UnitKind.Factory, fx, fy); resA -= facA; resB -= facB; builtMacro = true; }
            }
            else if (!savingForExpansion && totalFac >= 1 && totalAir == 0 && (tick >= airTickMin || intel.EnemyAir >= 1) && resA >= airA && resB >= airB)
            {
                if (TryFindBuildSpot(rts, primaryBase, UnitKind.Starport, out int sx, out int sy))
                { sink.Build(Array.Empty<int>(), UnitKind.Starport, sx, sy); resA -= airA; resB -= airB; builtMacro = true; }
            }
            else if (!savingForExpansion && totalBks >= 1 && totalTur < Math.Min(4, totalBases * 2) && (tick >= 1500 || intel.EnemyAir >= 2) && resA >= turA + 60)
            {
                var turBase = myBases[totalTur % myBases.Count];
                if (TryFindBuildSpot(rts, turBase, UnitKind.Turret, out int tx, out int ty))
                { sink.Build(Array.Empty<int>(), UnitKind.Turret, tx, ty); resA -= turA; builtMacro = true; }
            }
            else if (!savingForExpansion && totalBks < (resA >= 550 ? Math.Min(4, totalBases + 1) : (outnumbered ? 3 : 2)) && (totalBases >= 2 || outnumbered || resA >= 550) && tick >= 2000 && resA >= bksA + 120)
            {
                var hostBase = readyBases.Count > 1 ? readyBases[totalBks % readyBases.Count] : primaryBase;
                if (TryFindBuildSpot(rts, hostBase, UnitKind.Barracks, out int bx, out int by))
                { sink.Build(Array.Empty<int>(), UnitKind.Barracks, bx, by); resA -= bksA; builtMacro = true; }
            }
            else if (!savingForExpansion && totalFac < (resA >= 650 && resB >= 200 ? Math.Min(3, totalBases) : 2) && totalBases >= 2 && tick >= 3400 && resA >= facA + 120 && resB >= facB + 80)
            {
                var hostBase = readyBases.Count > 1 ? readyBases[totalFac % readyBases.Count] : primaryBase;
                if (TryFindBuildSpot(rts, hostBase, UnitKind.Factory, out int fx, out int fy))
                { sink.Build(Array.Empty<int>(), UnitKind.Factory, fx, fy); resA -= facA; resB -= facB; builtMacro = true; }
            }
            else if (!savingForExpansion && totalAir < 2 && totalBases >= 2 && tick >= 5400 && resA >= airA + 200 && resB >= airB + 150)
            {
                var hostBase = readyBases.Count > 1 ? readyBases[1] : primaryBase;
                if (TryFindBuildSpot(rts, hostBase, UnitKind.Starport, out int sx, out int sy))
                { sink.Build(Array.Empty<int>(), UnitKind.Starport, sx, sy); resA -= airA; resB -= airB; builtMacro = true; }
            }

            if (!builtMacro && !savingForExpansion && workersWithQueue < targetWorkers && resA >= wA &&
                totalPop < PlaytestRtsSystem.MaxUnitsPerPlayer - 10 &&
                rts.HasProducerWithCapacity(playerId, UnitKind.Base, maxQueue: 2) && tick % 30 == 0)
            {
                sink.Train(UnitKind.Worker); resA -= wA;
            }

            // 중후반 공/방 업그레이드 자동 투자 (병력 열세 시에는 병력 생산 우선)
            if (!builtMacro && !savingForExpansion && !outnumbered && totalBases >= 2 && totalFac >= 1 && tick % 180 == 0 && resA >= 280 && resB >= 140)
            {
                var auto = rts.GetPlayerAuto(playerId);
                if (auto != null && auto.ActiveResearchKind < 0 && auto.ResearchQueue.Count == 0)
                {
                    if (auto.WeaponLv <= auto.ArmorLv && auto.WeaponLv < 3) sink.Research(ResearchKind.Weapon);
                    else if (auto.ArmorLv < 3) sink.Research(ResearchKind.Armor);
                }
            }

            // ── 2) 상대 병력 수·조합 분석 기반 스타 상성 카운터 유닛 생산 (+ 테크·고급유닛 저축선!) ──
            int reserveTechA = 0, reserveTechB = 0;
            if (!savingForExpansion && baseThreat == null && !outnumbered && combatCount >= 4 && workers >= 6)
            {
                if (totalBks >= 1 && totalFac == 0 && (totalBases >= 2 || tick >= facTickMin) &&
                    rts.HasRemainingResource(ResourceType.TypeA) && rts.HasRemainingResource(ResourceType.TypeB))
                {
                    reserveTechA = facA; reserveTechB = facB;
                }
                else if (totalFac >= 1 && totalAir == 0 && (tick >= airTickMin || intel.EnemyAir >= 1) &&
                         rts.HasRemainingResource(ResourceType.TypeA) && rts.HasRemainingResource(ResourceType.TypeB))
                {
                    reserveTechA = airA; reserveTechB = airB;
                }
            }

            bool allowCombatTrain = !savingForExpansion || combatCount < 2 || baseThreat != null || outnumbered;
            bool allowUnitSave = baseThreat == null && !outnumbered && combatCount >= 5 && workers >= 6;
            if (allowCombatTrain && totalPop < PlaytestRtsSystem.MaxUnitsPerPlayer - 1)
            {
                // 자원이 넉넉하거나 열세이면 1틱에 최대 2기까지 생산 큐 투입
                int maxTrains = (outnumbered || resA >= 400) ? 2 : 1;
                for (int tr = 0; tr < maxTrains && totalPop < PlaytestRtsSystem.MaxUnitsPerPlayer - 1; tr++)
                {
                    if (!TryPickBestCounterUnit(rts, playerId, race, resA, resB, combatCount, myAntiAir, myAntiGround,
                        intel, reserveTechA, reserveTechB, allowUnitSave, ref trainIndex, out UnitKind chosen))
                        break;
                    PlaytestRtsSystem.GetUnitCost(chosen, out int cA, out int cB);
                    sink.Train(chosen);
                    resA -= cA; resB -= cB;
                    totalPop++;
                    combatCount++;
                    if (UnitCanHitAir(chosen)) myAntiAir++;
                    if (UnitCanHitGround(chosen)) myAntiGround++;
                }
            }

            // ── 3) 헌터 8인 FFA 전술 공격 · 방어 · 극후반 인구 상한 총공격(교착 방지!) ──
            int wavePhase = (playerId - 1) * 15;
            if ((tick + wavePhase) % 60 == 0)
            {
                bool nearPopCap = totalPop >= PlaytestRtsSystem.MaxUnitsPerPlayer - 8 || combatCount >= 28;
                bool twoPlayersLeft = intel.AlivePlayerCount <= 2;

                var idleSquad = new List<int>(64);
                var allRallySquad = new List<int>(64);
                bool idleHasAntiAir = false;
                long sumX = 0, sumY = 0;

                for (int i = 0; i < rts.Units.Count; i++)
                {
                    var u = rts.Units[i];
                    if (u.OwnerId != playerId || u.Hp <= 0 || !PlaytestRtsSystem.IsCombatUnit(u.Kind)) continue;
                    if (u.Order == UnitOrder.Idle)
                    {
                        idleSquad.Add(u.Id);
                        if (UnitCanHitAir(u.Kind)) idleHasAntiAir = true;
                        sumX += u.Xmm; sumY += u.Ymm;
                    }
                    // 극후반 인구 포화 총공격용: 대기 중이거나 현재 비교전(쿨다운 0) 이동 중인 유닛 합류
                    if (nearPopCap && (u.Order == UnitOrder.Idle || (u.Order == UnitOrder.AttackMove && u.CooldownLeft == 0)))
                        allRallySquad.Add(u.Id);
                }

                // 3-1) 본진/멀티 방어 최우선 (단, 공격 불가한 공중 위협에 지상군이 묶이지 않도록 필터링!)
                if (baseThreat != null && idleSquad.Count > 0 && (!baseThreat.IsFlying || idleHasAntiAir))
                {
                    sink.AttackMove(idleSquad.ToArray(), baseThreat.Xmm, baseThreat.Ymm);
                    return;
                }

                var enemyBase = rts.FindNearestEnemyBase(playerId, primaryBase.Xmm, primaryBase.Ymm);

                // 3-2) 극후반 인구 상한/대규모 병력 교착 해소: 1기씩 각개격파 금지, 최소 8~12기 이상 모아 일제 총공격(All-In)!
                if (nearPopCap && enemyBase != null)
                {
                    if ((tick + wavePhase) % 480 == 0 && allRallySquad.Count >= 12)
                    {
                        sink.AttackMove(allRallySquad.ToArray(), enemyBase.Xmm, enemyBase.Ymm);
                        return;
                    }
                    if (idleSquad.Count >= 8)
                    {
                        sink.AttackMove(idleSquad.ToArray(), enemyBase.Xmm, enemyBase.Ymm);
                        return;
                    }
                }

                if (idleSquad.Count == 0) return;

                int squadCx = (int)(sumX / idleSquad.Count);
                int squadCy = (int)(sumY / idleSquad.Count);

                // 이미 중앙에 도착한 병력은 즉시 가장 가까운 적 본진 공략!
                if (IsNearPoint(squadCx, squadCy, 128_000, 128_000, 30_000))
                {
                    var nearEnemy = rts.FindNearestEnemyBase(playerId, squadCx, squadCy);
                    if (nearEnemy != null) { sink.AttackMove(idleSquad.ToArray(), nearEnemy.Xmm, nearEnemy.Ymm); return; }
                }

                // 대규모 병력 집결 후 일제 공격이동 (초반 10기 → 중반 14기 → 후반 18기)
                int minWave = tick < 2400 ? 10 : (tick < 4800 ? 14 : 18);
#if DEBUG
                if (_debugPersona.Active && _debugPersona.WaveSizeDelta != 0)
                    minWave = Math.Max(5, minWave + _debugPersona.WaveSizeDelta);
#endif
                if (twoPlayersLeft) minWave = Math.Min(minWave, 12);
                if (intel.EnemyCombatTotal >= 14 && combatCount < intel.EnemyCombatTotal - 3 && !nearPopCap)
                    minWave = Math.Max(minWave, 16); // 열세일 때는 소규모 각개격파 방지, 모아서 반격!

                if (idleSquad.Count >= minWave || (idleSquad.Count >= 10 && tick >= 2400 && (tick + wavePhase) % 600 == 0))
                {
                    int route = (twoPlayersLeft || nearPopCap) ? 1 : ((waveCounter + playerId) % 3);
                    waveCounter++;
                    int targetX, targetY;
                    if (route == 0)
                    {
                        // 중앙 헌터 고지대 장악 (초중반 다자 난전)
                        targetX = 128_000 + ((playerId % 2 == 0) ? 5_000 : -5_000);
                        targetY = 128_000 + ((playerId <= 4) ? -5_000 : 5_000);
                    }
                    else
                    {
                        if (enemyBase != null) { targetX = enemyBase.Xmm; targetY = enemyBase.Ymm; }
                        else { targetX = 128_000; targetY = 128_000; }
                    }
                    sink.AttackMove(idleSquad.ToArray(), targetX, targetY);
                }
                else if (idleSquad.Count >= 4 && (tick + wavePhase) % 120 == 0)
                {
                    // 출격 전 본진→중앙 방향 전방 집결지(14m 앞)에 병력을 한 데 모아 대형 형성
                    long dx = 128_000L - primaryBase.Xmm;
                    long dy = 128_000L - primaryBase.Ymm;
                    long dist = LockstepKit.Core.DeterministicMath.Length(dx, dy);
                    if (dist > 14_000)
                    {
                        int rallyX = primaryBase.Xmm + (int)((dx * 14_000L) / dist);
                        int rallyY = primaryBase.Ymm + (int)((dy * 14_000L) / dist);
                        var stray = new List<int>(idleSquad.Count);
                        for (int i = 0; i < rts.Units.Count; i++)
                        {
                            var u = rts.Units[i];
                            if (u.OwnerId != playerId || u.Hp <= 0 || !PlaytestRtsSystem.IsCombatUnit(u.Kind) || u.Order != UnitOrder.Idle) continue;
                            if (!IsNearPoint(u.Xmm, u.Ymm, rallyX, rallyY, 12_000))
                                stray.Add(u.Id);
                        }
                        if (stray.Count > 0)
                            sink.AttackMove(stray.ToArray(), rallyX, rallyY);
                    }
                }
            }
        }

        private static bool TryPickBestCounterUnit(
            PlaytestRtsSystem rts,
            int playerId,
            RaceKind race,
            int resA,
            int resB,
            int myCombatTotal,
            int myAntiAir,
            int myAntiGround,
            in EnemyIntel intel,
            int reserveA,
            int reserveB,
            bool allowUnitSave,
            ref int trainIndex,
            out UnitKind bestUnit)
        {
            bestUnit = UnitKind.Marine;
            var roster = StarCraftSpecs.GetRaceCombatUnits(race);
            bool hasRemA = rts.HasRemainingResource(ResourceType.TypeA);
            bool hasRemB = rts.HasRemainingResource(ResourceType.TypeB);

            int[] scores = new int[roster.Length];
            int[] costAs = new int[roster.Length];
            int[] costBs = new int[roster.Length];
            int idealScore = int.MinValue;
            int idealOffset = -1;

            for (int attempt = 0; attempt < roster.Length; attempt++)
            {
                scores[attempt] = int.MinValue;
                int idx = (trainIndex + attempt) % roster.Length;
                var cand = roster[idx];

                var prodKind = PlaytestRtsSystem.GetProducerBuilding(cand);
                if (!rts.HasProducerWithCapacity(playerId, prodKind, maxQueue: 2)) continue;
                PlaytestRtsSystem.GetUnitCost(cand, out int cA, out int cB);
                costAs[attempt] = cA;
                costBs[attempt] = cB;

                bool affordableNow = resA >= cA && resB >= cB;
                if (!affordableNow)
                {
                    if (!allowUnitSave) continue;
                    if (cA > resA && !hasRemA) continue;
                    if (cB > resB && !hasRemB) continue;
                }

                int existing = rts.CountUnitsOfKindIncludingQueued(playerId, cand);

                // 1) 비공격·마법·특수·디텍터 유닛 상한 (전선 주력 부족 방지)
                if (cand == UnitKind.Medic || cand == UnitKind.HighTemplar || cand == UnitKind.Defiler ||
                    cand == UnitKind.Ghost || cand == UnitKind.ScienceVessel || cand == UnitKind.DarkArchon ||
                    cand == UnitKind.Arbiter || cand == UnitKind.Queen || cand == UnitKind.InfestedTerran ||
                    cand == UnitKind.Observer || cand == UnitKind.Overlord)
                {
                    bool isDet = cand == UnitKind.ScienceVessel || cand == UnitKind.Observer || cand == UnitKind.Overlord;
                    int supCap = (isDet || cand == UnitKind.DarkArchon || cand == UnitKind.Arbiter || cand == UnitKind.Queen)
                        ? (myCombatTotal >= 18 || intel.EnemyCloakThreat >= 2 ? 2 : 1)
                        : (myCombatTotal >= 20 ? 3 : 2);
                    int minArmy = (isDet && intel.EnemyCloakThreat > 0) ? 3 : 5;
                    if (myCombatTotal < minArmy || existing >= supCap) continue;
                }
                if (cand == UnitKind.DarkTemplar && existing >= 4) continue;

                // 2) 대공 전용 유닛(커세어·스커지·발키리·디바우러) — 적 공중이 없으면 절대 생산 금지! 적 공중 수에 비례해 제한
                if (cand == UnitKind.Corsair || cand == UnitKind.Scourge || cand == UnitKind.Valkyrie || cand == UnitKind.Devourer)
                {
                    if (intel.EnemyAir <= 0) continue;
                    int aaCap = cand == UnitKind.Scourge
                        ? Math.Min(6, intel.EnemyAir * 2)
                        : Math.Min(4, Math.Max(1, intel.EnemyAir));
                    if (existing >= aaCap) continue;
                }

                // 3) 초저속 공성 유닛(리버) 과다 편중 방지
                if (cand == UnitKind.Reaver)
                {
                    int reaverCap = Math.Min(4, Math.Max(1, myCombatTotal / 6));
                    if (existing >= reaverCap) continue;
                }

                ref readonly var sp = ref StarCraftSpecs.GetSpec(cand);
                bool canAir = UnitCanHitAir(cand);
                bool canGround = UnitCanHitGround(cand);

                int score = 100 + (attempt == 0 ? 12 : 0);

                // 주력 코어 병종은 중복 페널티를 낮춰 안정적 물량 형성
                bool isCore = cand == UnitKind.Marine || cand == UnitKind.Goliath || cand == UnitKind.SiegeTank ||
                              cand == UnitKind.Zealot || cand == UnitKind.Dragoon || cand == UnitKind.Archon ||
                              cand == UnitKind.Zergling || cand == UnitKind.Hydralisk || cand == UnitKind.Mutalisk;
                score -= existing * (isCore ? 7 : 15);

                // 대지 최소 화력 보장 (적 본진 파괴 불능 방지!)
                if (myAntiGround < 5 && canGround) score += 75;

                // [카운터 1] 적 공중 병력 대응
                if (intel.EnemyAir >= 1)
                {
                    if (myAntiAir < intel.EnemyAir + 2)
                    {
                        if (canAir)
                        {
                            score += 85;
                            if (cand == UnitKind.Goliath || cand == UnitKind.Dragoon || cand == UnitKind.Hydralisk ||
                                cand == UnitKind.Corsair || cand == UnitKind.Scourge || cand == UnitKind.Valkyrie ||
                                cand == UnitKind.Scout || cand == UnitKind.Devourer)
                                score += 30;
                            if (cand == UnitKind.Devourer && existing < 3) score += 18;
                        }
                        else
                        {
                            score -= 55;
                        }
                    }
                    else if (canAir)
                    {
                        score += 20;
                        if (cand == UnitKind.Devourer && existing < 2) score += 24;
                    }
                }

                // [카운터 2] 적 소형(물량: 저글링·마린·질럿) 대응 — 광역·진동형 우대
                if (intel.EnemySmall >= 4)
                {
                    if (sp.Splash != SplashKind.None || sp.GroundDamageType == DamageType.Concussive ||
                        cand == UnitKind.Firebat || cand == UnitKind.Vulture || cand == UnitKind.Archon ||
                        cand == UnitKind.HighTemplar || cand == UnitKind.Lurker || cand == UnitKind.Mutalisk)
                        score += 45;
                }

                // [카운터 3] 적 대형(중장갑: 탱크·드라군·울트라·리버) 대응 — 폭발형·고화력 우대
                if (intel.EnemyLarge >= 3)
                {
                    if (sp.GroundDamageType == DamageType.Explosive || cand == UnitKind.SiegeTank ||
                        cand == UnitKind.Battlecruiser || cand == UnitKind.Dragoon || cand == UnitKind.Carrier ||
                        cand == UnitKind.Reaver || cand == UnitKind.Hydralisk || cand == UnitKind.Ultralisk ||
                        cand == UnitKind.Defiler || cand == UnitKind.Guardian)
                        score += 45;
                }

                // [카운터 4] 적 은폐 위협(다템·러커·레이스·고스트·아비터) 대응 — 이동 디텍터 최우선 생산!
                if (cand == UnitKind.ScienceVessel || cand == UnitKind.Observer || cand == UnitKind.Overlord)
                {
                    if (intel.EnemyCloakThreat > 0)
                        score += existing == 0 ? 110 : 55;
                    else if (existing == 0 && myCombatTotal >= 8)
                        score += 24;
                }

                // 2~3티어 핵심 특화 유닛(다템·러커·가디언·캐리어·배틀·울트라·아콘·시즈·아비터·발키리) 편성 보너스
                if (cand == UnitKind.DarkTemplar && existing < 3) score += 28;
                if (cand == UnitKind.Lurker && myCombatTotal >= 6 && existing < 3) score += 34;
                if (cand == UnitKind.Guardian && myCombatTotal >= 8 && existing < 3) score += 34 + (intel.EnemyGround >= 4 ? 16 : 0);
                if (myCombatTotal >= 10 && existing < 3 && (cand == UnitKind.Battlecruiser || cand == UnitKind.Carrier ||
                    cand == UnitKind.Ultralisk || cand == UnitKind.Archon || cand == UnitKind.SiegeTank ||
                    cand == UnitKind.Arbiter || cand == UnitKind.Valkyrie || cand == UnitKind.Scout))
                    score += 28;

#if DEBUG
                if (_debugPersona.Active)
                {
                    if (sp.ProducerBuilding == UnitKind.Barracks && _debugPersona.Tier1Bonus != 0)
                        score += _debugPersona.Tier1Bonus;
                    if (sp.ProducerBuilding == UnitKind.Factory && _debugPersona.FactoryBonus != 0)
                        score += _debugPersona.FactoryBonus;
                    if (sp.IsFlying && canGround && _debugPersona.AirBonus != 0)
                        score += _debugPersona.AirBonus;
                    if (_debugPersona.CasterBonus != 0 && sp.MaxEnergy > 0 && existing < 2)
                        score += _debugPersona.CasterBonus;
                }
#endif

                scores[attempt] = score;
                if (score > idealScore)
                {
                    idealScore = score;
                    idealOffset = attempt;
                }
            }

            if (idealOffset < 0) return false;

            // 1순위 이상적 카운터 유닛이 지금 바로 살 수 있고 테크 저축선도 지키면 즉시 생산!
            int idealA = costAs[idealOffset];
            int idealB = costBs[idealOffset];
            bool idealOkTech = (idealA == 0 || resA - idealA >= reserveA) && (idealB == 0 || resB - idealB >= reserveB);
            if (resA >= idealA && resB >= idealB && idealOkTech)
            {
                bestUnit = roster[(trainIndex + idealOffset) % roster.Length];
                trainIndex = (trainIndex + idealOffset + 1) % roster.Length;
                return true;
            }

            // 1순위 고급 유닛(러커·가디언·디바우러·캐리어·배틀 등) 자원 부족 시 → AI 자동 저축선 설정!
            // 저축선을 초과하는 잉여 자원으로만 보조 병종(예: 0가스 저글링·마린·질럿)을 생산하고 가스를 지켜냄!
            int saveA = Math.Max(reserveA, allowUnitSave ? idealA : 0);
            int saveB = Math.Max(reserveB, allowUnitSave ? idealB : 0);

            int bestSubScore = int.MinValue;
            int bestSubOffset = -1;
            for (int attempt = 0; attempt < roster.Length; attempt++)
            {
                if (scores[attempt] == int.MinValue) continue;
                int cA = costAs[attempt];
                int cB = costBs[attempt];
                if (resA < cA || resB < cB) continue;
                if (cA > 0 && resA - cA < saveA) continue;
                if (cB > 0 && resB - cB < saveB) continue;
                if (scores[attempt] > bestSubScore)
                {
                    bestSubScore = scores[attempt];
                    bestSubOffset = attempt;
                }
            }

            if (bestSubOffset < 0) return false;
            bestUnit = roster[(trainIndex + bestSubOffset) % roster.Length];
            trainIndex = (trainIndex + bestSubOffset + 1) % roster.Length;
            return true;
        }

        private static EnemyIntel GatherEnemyIntel(
            PlaytestRtsSystem rts, int playerId, PlaytestRtsSystem.UnitState primaryBase, List<PlaytestRtsSystem.UnitState> myBases)
        {
            var intel = new EnemyIntel();
            int aliveMask = 0;
            for (int i = 0; i < rts.Units.Count; i++)
            {
                var u = rts.Units[i];
                if (u.Hp > 0 && u.Kind == UnitKind.Base)
                {
                    int bit = 1 << u.OwnerId;
                    if ((aliveMask & bit) == 0) { aliveMask |= bit; intel.AlivePlayerCount++; }
                }
            }

            var rivalBase = rts.FindNearestEnemyBase(playerId, primaryBase.Xmm, primaryBase.Ymm);
            intel.RivalPlayerId = rivalBase != null ? rivalBase.OwnerId : -1;

            const long nearAlertR2 = 42_000L * 42_000L;
            const long airAlertR2 = 85_000L * 85_000L;
            for (int i = 0; i < rts.Units.Count; i++)
            {
                var u = rts.Units[i];
                if (u.Hp <= 0 || !rts.IsEnemy(playerId, u.OwnerId) || !PlaytestRtsSystem.IsCombatUnit(u.Kind))
                    continue;

                bool countIt = (u.OwnerId == intel.RivalPlayerId);
                if (!countIt)
                {
                    long limR2 = u.IsFlying ? airAlertR2 : nearAlertR2;
                    for (int bi = 0; bi < myBases.Count; bi++)
                    {
                        long dx = u.Xmm - myBases[bi].Xmm, dy = u.Ymm - myBases[bi].Ymm;
                        if (dx * dx + dy * dy <= limR2) { countIt = true; break; }
                    }
                }
                if (!countIt) continue;

                intel.EnemyCombatTotal++;
                if (u.Kind == UnitKind.DarkTemplar || u.Kind == UnitKind.Lurker || u.Kind == UnitKind.Wraith ||
                    u.Kind == UnitKind.Ghost || u.Kind == UnitKind.Arbiter || u.Kind == UnitKind.Observer)
                    intel.EnemyCloakThreat++;
                if (u.IsFlying)
                {
                    intel.EnemyAir++;
                }
                else
                {
                    intel.EnemyGround++;
                    if (StarCraftSpecs.HasCombatSpec(u.Kind))
                    {
                        var sz = StarCraftSpecs.GetSpec(u.Kind).Size;
                        if (sz == UnitSize.Small) intel.EnemySmall++;
                        else if (sz == UnitSize.Large) intel.EnemyLarge++;
                    }
                }
            }
            return intel;
        }

        private static bool UnitCanHitAir(UnitKind kind)
        {
            if (kind == UnitKind.Carrier) return true;
            if (!StarCraftSpecs.HasCombatSpec(kind)) return false;
            return StarCraftSpecs.GetSpec(kind).AirDamage > 0;
        }

        private static bool UnitCanHitGround(UnitKind kind)
        {
            if (kind == UnitKind.Carrier) return true;
            if (!StarCraftSpecs.HasCombatSpec(kind)) return false;
            return StarCraftSpecs.GetSpec(kind).GroundDamage > 0;
        }

        private static PlaytestRtsSystem.UnitState FindBaseThreat(
            PlaytestRtsSystem rts, int playerId, List<PlaytestRtsSystem.UnitState> myBases, long threatRadiusMm, bool hasAnyAntiAir)
        {
            long r2 = threatRadiusMm * threatRadiusMm;
            PlaytestRtsSystem.UnitState airFallback = null;
            for (int bi = 0; bi < myBases.Count; bi++)
            {
                var b = myBases[bi];
                for (int i = 0; i < rts.Units.Count; i++)
                {
                    var e = rts.Units[i];
                    if (e.Hp <= 0 || !rts.IsEnemy(playerId, e.OwnerId)) continue;
                    long dx = e.Xmm - b.Xmm, dy = e.Ymm - b.Ymm;
                    if (dx * dx + dy * dy > r2) continue;
                    if (!e.IsFlying) return e; // 지상 위협 최우선
                    if (hasAnyAntiAir && airFallback == null) airFallback = e;
                }
            }
            return airFallback;
        }

        private static bool IsNearPoint(int x, int y, int px, int py, int radiusMm)
        {
            long dx = x - px, dy = y - py;
            return dx * dx + dy * dy <= (long)radiusMm * radiusMm;
        }

        private static PlaytestRtsSystem.UnitState FindReassignableWorker(PlaytestRtsSystem rts, int playerId, ResourceType currentType)
        {
            for (int i = 0; i < rts.Units.Count; i++)
            {
                var u = rts.Units[i];
                if (u.OwnerId != playerId || u.Hp <= 0 || u.Kind != UnitKind.Worker) continue;
                if (u.Order != UnitOrder.Gather || u.CarryAmount > 0 || u.GatherWorkTicks > 5) continue;
                var node = rts.FindResourceNode(u.TargetResourceId);
                var t = node != null ? node.Type : u.DesiredResourceType;
                if (t == currentType) return u;
            }
            return null;
        }

        private static PlaytestRtsSystem.UnitState FindTransferableWorkerNearBase(
            PlaytestRtsSystem rts, int playerId, int baseXmm, int baseYmm, int radiusMm)
        {
            long r2 = (long)radiusMm * radiusMm;
            for (int i = 0; i < rts.Units.Count; i++)
            {
                var u = rts.Units[i];
                if (u.OwnerId != playerId || u.Hp <= 0 || u.Kind != UnitKind.Worker) continue;
                if (u.Order != UnitOrder.Gather || u.CarryAmount > 0 || u.GatherWorkTicks > 5) continue;
                long dx = u.Xmm - baseXmm, dy = u.Ymm - baseYmm;
                if (dx * dx + dy * dy <= r2) return u;
            }
            return null;
        }

        public static bool TryFindExpansionSite(PlaytestRtsSystem rts, int playerId, int refXmm, int refYmm, out int outX, out int outY)
        {
            outX = 0; outY = 0;
            long bestD2 = long.MaxValue;
            bool found = false;
            var sites = rts.ExpansionSites;
            int[,] nudges =
            {
                { 0, 0 }, { 2_500, 0 }, { -2_500, 0 }, { 0, 2_500 }, { 0, -2_500 },
                { 2_500, 2_500 }, { -2_500, 2_500 }, { 2_500, -2_500 }, { -2_500, -2_500 },
            };

            for (int i = 0; i < sites.Count; i++)
            {
                var s = sites[i];

                bool occupied = false;
                for (int uIdx = 0; uIdx < rts.Units.Count; uIdx++)
                {
                    var u = rts.Units[uIdx];
                    if (u.Hp <= 0) continue;
                    long udx = u.Xmm - s.Xmm, udy = u.Ymm - s.Ymm;
                    if (u.Kind == UnitKind.Base && udx * udx + udy * udy <= 18_000L * 18_000L) { occupied = true; break; }
                    if (rts.IsEnemy(playerId, u.OwnerId) && udx * udx + udy * udy <= 22_000L * 22_000L) { occupied = true; break; }
                }
                if (occupied) continue;

                int placeX = s.Xmm, placeY = s.Ymm;
                bool canPlace = false;
                for (int n = 0; n < nudges.GetLength(0); n++)
                {
                    int cx = s.Xmm + nudges[n, 0];
                    int cy = s.Ymm + nudges[n, 1];
                    if (rts.CanPlaceBuilding(UnitKind.Base, cx, cy))
                    { placeX = cx; placeY = cy; canPlace = true; break; }
                }
                if (!canPlace) continue;

                long dx = placeX - refXmm, dy = placeY - refYmm;
                long d2 = dx * dx + dy * dy;
                if (d2 < bestD2) { bestD2 = d2; outX = placeX; outY = placeY; found = true; }
            }
            return found;
        }

        public static bool TryFindBuildSpot(PlaytestRtsSystem rts, PlaytestRtsSystem.UnitState myBase, UnitKind kind, out int outX, out int outY)
        {
            outX = 0; outY = 0;
            // 본진 중심에서 중앙 방향(안쪽)을 우선으로 반경 7m~16m 원형 탐색 (8방 헌터 고지대 어디서나 안정적 배치!)
            int toCenterX = PlaytestRtsSystem.MapWidthMm / 2 - myBase.Xmm;
            int toCenterY = PlaytestRtsSystem.MapHeightMm / 2 - myBase.Ymm;
            int dirX = toCenterX >= 0 ? 1 : -1;
            int dirY = toCenterY >= 0 ? 1 : -1;

            int[,] offsets =
            {
                { 8_000, 2_000 }, { 2_000, 8_000 }, { 7_500, 7_500 },
                { -7_500, 4_000 }, { 4_000, -7_500 }, { 11_500, 3_500 },
                { 3_500, 11_500 }, { 10_500, 10_500 }, { -9_500, -2_000 },
                { -2_000, -9_500 }, { 12_500, -4_500 }, { -4_500, 12_500 },
                { 14_000, 0 }, { 0, 14_000 }, { -11_000, 7_000 }, { 7_000, -11_000 },
            };

            for (int i = 0; i < offsets.GetLength(0); i++)
            {
                int cx = myBase.Xmm + dirX * offsets[i, 0];
                int cy = myBase.Ymm + dirY * offsets[i, 1];
                if (rts.CanPlaceBuilding(kind, cx, cy))
                { outX = cx; outY = cy; return true; }
            }
            return false;
        }
    }
}
