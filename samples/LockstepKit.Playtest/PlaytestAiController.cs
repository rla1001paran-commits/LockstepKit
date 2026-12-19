using System;
using System.Collections.Generic;
using LockstepKit.Simulation.Commands;

namespace LockstepKit.Playtest
{
    /// <summary>
    /// 1v1 로컬, 4인 데디케이티드 네트워크, 헤드리스 진단에 공용으로 쓰이는 결정론적 RTS AI 컨트롤러.
    /// - 본진 1개 + 일꾼 1기 시작 → A/B 자원 균형 채집 → 전용 생산 건물(병영/사격장/공장) 건설 → 멀티 본진 확장
    /// - 중앙 집중 대신 북/남/서/동 외곽 공격 채널·적 멀티 견제·중앙 고지를 번갈아 공략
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
        }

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

            var myBases = new List<PlaytestRtsSystem.UnitState>(4);
            var readyBases = new List<PlaytestRtsSystem.UnitState>(4);
            for (int i = 0; i < rts.Units.Count; i++)
            {
                var u = rts.Units[i];
                if (u.OwnerId == playerId && u.Hp > 0 && u.Kind == UnitKind.Base)
                {
                    myBases.Add(u);
                    if (!u.IsUnderConstruction) readyBases.Add(u);
                }
            }
            var primaryBase = readyBases.Count > 0 ? readyBases[0] : (myBases.Count > 0 ? myBases[0] : null);

            // ── 0) 일꾼 A/B 자원 균형 배치 + 유휴 일꾼 투입 + 멀티 본진 인력 분배 ──
            int workers = rts.CountUnitsOfKind(playerId, UnitKind.Worker);
            int aWorkers = rts.CountWorkersByResourceType(playerId, ResourceType.TypeA);
            int bWorkers = rts.CountWorkersByResourceType(playerId, ResourceType.TypeB);
            int desiredB = workers < 4 ? 0 : Math.Max(1, (workers * 38) / 100);
            if (resB < 60 && resA >= 150 && workers >= 4) desiredB = Math.Min(workers - 2, desiredB + 1);

            for (int i = 0; i < rts.Units.Count; i++)
            {
                var u = rts.Units[i];
                if (u.OwnerId != playerId || u.Hp <= 0 || u.Kind != UnitKind.Worker || u.Order != UnitOrder.Idle) continue;

                var nearBase = rts.FindNearestBase(playerId, u.Xmm, u.Ymm, completedOnly: true) ?? primaryBase;
                int refX = nearBase != null ? nearBase.Xmm : u.Xmm;
                int refY = nearBase != null ? nearBase.Ymm : u.Ymm;

                var wantResType = (bWorkers < desiredB) ? ResourceType.TypeB : ResourceType.TypeA;
                var rn = rts.FindBestResourceNode(refX, refY, wantResType, 400_000, playerId, u.Id)
                      ?? rts.FindBestResourceNode(refX, refY, null, 400_000, playerId, u.Id);
                if (rn != null)
                {
                    sink.Gather(new[] { u.Id }, rn.Id);
                    if (rn.Type == ResourceType.TypeB) bWorkers++;
                    else aWorkers++;
                }
            }

            // A/B 비중이 크게 치우쳤으면(예: B일꾼이 0기인데 총 일꾼 4기 이상) 빈손 일꾼 1기만 부드럽게 전환
            if (tick % 45 == 0 && primaryBase != null && workers >= 4)
            {
                if (bWorkers < desiredB && aWorkers > 2)
                {
                    var candidate = FindReassignableWorker(rts, playerId, ResourceType.TypeA);
                    if (candidate != null)
                    {
                        var nearBase = rts.FindNearestBase(playerId, candidate.Xmm, candidate.Ymm, completedOnly: true) ?? primaryBase;
                        var bNode = rts.FindBestResourceNode(nearBase.Xmm, nearBase.Ymm, ResourceType.TypeB, 400_000, playerId, candidate.Id);
                        if (bNode != null)
                        {
                            sink.Gather(new[] { candidate.Id }, bNode.Id);
                            aWorkers--;
                            bWorkers++;
                        }
                    }
                }
                else if (aWorkers < 2 && bWorkers > 2)
                {
                    var candidate = FindReassignableWorker(rts, playerId, ResourceType.TypeB);
                    if (candidate != null)
                    {
                        var nearBase = rts.FindNearestBase(playerId, candidate.Xmm, candidate.Ymm, completedOnly: true) ?? primaryBase;
                        var aNode = rts.FindBestResourceNode(nearBase.Xmm, nearBase.Ymm, ResourceType.TypeA, 400_000, playerId, candidate.Id);
                        if (aNode != null)
                        {
                            sink.Gather(new[] { candidate.Id }, aNode.Id);
                            bWorkers--;
                            aWorkers++;
                        }
                    }
                }
            }

            // 완공된 멀티 본진에 근처 일꾼이 부족하면 잉여 일꾼 1기씩 파견
            if (tick % 60 == 0 && readyBases.Count >= 2 && workers >= 8)
            {
                for (int bi = 1; bi < readyBases.Count; bi++)
                {
                    var expBase = readyBases[bi];
                    int nearExpWorkers = CountWorkersNear(rts, playerId, expBase.Xmm, expBase.Ymm, 22_000);
                    if (nearExpWorkers >= 4) continue;
                    var donor = FindFarSpareWorker(rts, playerId, expBase.Xmm, expBase.Ymm, 40_000);
                    if (donor != null)
                    {
                        var wantT = (nearExpWorkers % 3 == 2) ? ResourceType.TypeB : ResourceType.TypeA;
                        var rn = rts.FindBestResourceNode(expBase.Xmm, expBase.Ymm, wantT, 35_000, playerId, donor.Id)
                              ?? rts.FindBestResourceNode(expBase.Xmm, expBase.Ymm, null, 35_000, playerId, donor.Id);
                        if (rn != null)
                        {
                            sink.Gather(new[] { donor.Id }, rn.Id);
                            break;
                        }
                    }
                }
            }

            // ── 1) 경제·기술·멀티 건설 (1본진 1일꾼에서 시작해 단계적 확장) ──
            int totalBases = myBases.Count;
            int totalBarracks = rts.CountUnitsOfKind(playerId, UnitKind.Barracks, completedOnly: false);
            int readyBarracks = rts.CountUnitsOfKind(playerId, UnitKind.Barracks, completedOnly: true);
            int totalRanges = rts.CountUnitsOfKind(playerId, UnitKind.Range, completedOnly: false);
            int readyRanges = rts.CountUnitsOfKind(playerId, UnitKind.Range, completedOnly: true);
            int totalFactories = rts.CountUnitsOfKind(playerId, UnitKind.Factory, completedOnly: false);
            int readyFactories = rts.CountUnitsOfKind(playerId, UnitKind.Factory, completedOnly: true);
            int totalTurrets = rts.CountUnitsOfKind(playerId, UnitKind.Turret, completedOnly: false);

            int targetWorkers = Math.Min(PlaytestRtsSystem.MaxWorkersPerPlayer, Math.Max(8, totalBases * 8));
            bool builtOrTrainedMacro = false;

            PlaytestRtsSystem.GetUnitCost(UnitKind.Worker, out int wA, out int wB);
            PlaytestRtsSystem.GetUnitCost(UnitKind.Barracks, out int bksA, out int bksB);
            PlaytestRtsSystem.GetUnitCost(UnitKind.Range, out int rngA, out int rngB);
            PlaytestRtsSystem.GetUnitCost(UnitKind.Factory, out int facA, out int facB);
            PlaytestRtsSystem.GetUnitCost(UnitKind.Turret, out int turA, out int turB);
            PlaytestRtsSystem.GetUnitCost(UnitKind.Base, out int expA, out int expB);

            // 초반 일꾼 최우선 확보 (4기까지 즉시 충원)
            if (readyBases.Count > 0 && workers < 4 && resA >= wA && resB >= wB)
            {
                sink.Train(UnitKind.Worker);
                resA -= wA; resB -= wB;
                builtOrTrainedMacro = true;
            }
            // 1차 병영 (생체 보병 생산 건물)
            else if (primaryBase != null && totalBarracks == 0 && workers >= 4 && resA >= bksA && resB >= bksB)
            {
                if (TryFindBuildSpot(rts, primaryBase, UnitKind.Barracks, out int bx, out int by))
                {
                    sink.Build(Array.Empty<int>(), UnitKind.Barracks, bx, by);
                    resA -= bksA; resB -= bksB;
                    builtOrTrainedMacro = true;
                }
            }
            // 2단계 일꾼 증원 (7기까지)
            else if (readyBases.Count > 0 && workers < 7 && resA >= wA && resB >= wB)
            {
                sink.Train(UnitKind.Worker);
                resA -= wA; resB -= wB;
                builtOrTrainedMacro = true;
            }
            // 생체 원거리 사격장 (Range)
            else if (primaryBase != null && totalBarracks >= 1 && totalRanges == 0 && resA >= rngA && resB >= rngB)
            {
                if (TryFindBuildSpot(rts, primaryBase, UnitKind.Range, out int rx, out int ry))
                {
                    sink.Build(Array.Empty<int>(), UnitKind.Range, rx, ry);
                    resA -= rngA; resB -= rngB;
                    builtOrTrainedMacro = true;
                }
            }
            // 기계 군수공장 (Factory — B자원 기계 비중 핵심 건물!)
            else if (primaryBase != null && totalBarracks >= 1 && totalFactories == 0 && resA >= facA && resB >= facB)
            {
                if (TryFindBuildSpot(rts, primaryBase, UnitKind.Factory, out int fx, out int fy))
                {
                    sink.Build(Array.Empty<int>(), UnitKind.Factory, fx, fy);
                    resA -= facA; resB -= facB;
                    builtOrTrainedMacro = true;
                }
            }
            // 멀티 본진 확장 (규칙 11: 앞마당 → 외곽 전략 멀티!)
            else if (primaryBase != null && totalBases < 2 && workers >= 7 && totalBarracks >= 1 && tick >= 260 && resA >= expA && resB >= expB)
            {
                if (TryFindExpansionSite(rts, playerId, primaryBase.Xmm, primaryBase.Ymm, out int ex, out int ey))
                {
                    sink.Build(Array.Empty<int>(), UnitKind.Base, ex, ey);
                    resA -= expA; resB -= expB;
                    builtOrTrainedMacro = true;
                }
            }
            // 방어 포탑 (본진·멀티당 최대 2기)
            else if (primaryBase != null && totalBarracks >= 1 && totalTurrets < Math.Min(4, totalBases * 2) && tick > 260 && resA >= turA + 40 && resB >= turB)
            {
                var turBase = myBases[totalTurrets % myBases.Count];
                if (TryFindBuildSpot(rts, turBase, UnitKind.Turret, out int tx, out int ty))
                {
                    sink.Build(Array.Empty<int>(), UnitKind.Turret, tx, ty);
                    resA -= turA; resB -= turB;
                    builtOrTrainedMacro = true;
                }
            }
            // 3번째 멀티 확장 (중후반)
            else if (primaryBase != null && totalBases < 3 && workers >= 12 && tick >= 900 && resA >= expA && resB >= expB)
            {
                if (TryFindExpansionSite(rts, playerId, primaryBase.Xmm, primaryBase.Ymm, out int ex, out int ey))
                {
                    sink.Build(Array.Empty<int>(), UnitKind.Base, ex, ey);
                    resA -= expA; resB -= expB;
                    builtOrTrainedMacro = true;
                }
            }
            // 생산 건물 2차 증설
            else if (primaryBase != null && totalBarracks < 2 && tick > 550 && resA >= bksA + 120)
            {
                var hostBase = readyBases.Count > 1 ? readyBases[1] : primaryBase;
                if (TryFindBuildSpot(rts, hostBase, UnitKind.Barracks, out int bx, out int by))
                {
                    sink.Build(Array.Empty<int>(), UnitKind.Barracks, bx, by);
                    resA -= bksA; resB -= bksB;
                    builtOrTrainedMacro = true;
                }
            }
            else if (primaryBase != null && totalFactories < 2 && tick > 720 && resA >= facA + 100 && resB >= facB + 80)
            {
                var hostBase = readyBases.Count > 1 ? readyBases[1] : primaryBase;
                if (TryFindBuildSpot(rts, hostBase, UnitKind.Factory, out int fx, out int fy))
                {
                    sink.Build(Array.Empty<int>(), UnitKind.Factory, fx, fy);
                    resA -= facA; resB -= facB;
                    builtOrTrainedMacro = true;
                }
            }

            // 멀티 포함 목표 일꾼 수까지 지속 충원
            if (!builtOrTrainedMacro && readyBases.Count > 0 && workers < targetWorkers && resA >= wA && resB >= wB && tick % 30 == 0)
            {
                sink.Train(UnitKind.Worker);
                resA -= wA; resB -= wB;
            }

            // ── 2) 전용 생산 건물에서 생체(A비중) + 기계(B비중) 병력 생산 ──
            if (rts.CountUnits(playerId) < PlaytestRtsSystem.MaxUnitsPerPlayer - 2)
            {
                UnitKind[] cycle;
                switch (playerId)
                {
                    case 1: cycle = new[] { UnitKind.Infantry, UnitKind.Heavy, UnitKind.Ranger, UnitKind.Infantry, UnitKind.Heavy }; break;
                    case 2: cycle = new[] { UnitKind.Ranger, UnitKind.Heavy, UnitKind.Infantry, UnitKind.Ranger, UnitKind.Heavy }; break;
                    case 3: cycle = new[] { UnitKind.Infantry, UnitKind.Ranger, UnitKind.Heavy, UnitKind.Infantry, UnitKind.Ranger }; break;
                    default: cycle = new[] { UnitKind.Heavy, UnitKind.Infantry, UnitKind.Ranger, UnitKind.Heavy, UnitKind.Infantry }; break;
                }

                // 멀티 확장 준비 중이면 A자원을 약간 아낌 (병력이 4기 이상일 때)
                int combatCount = rts.CountUnits(playerId) - workers;
                bool savingForExpansion = totalBases < 2 && workers >= 7 && totalBarracks >= 1 && tick >= 260 && combatCount >= 4 && resA < expA;

                if (!savingForExpansion)
                {
                    for (int attempt = 0; attempt < 3; attempt++)
                    {
                        var want = cycle[(trainIndex + attempt) % cycle.Length];
                        bool hasProducer = (want == UnitKind.Infantry && readyBarracks > 0)
                                        || (want == UnitKind.Ranger && readyRanges > 0)
                                        || (want == UnitKind.Heavy && readyFactories > 0);
                        if (!hasProducer) continue;

                        PlaytestRtsSystem.GetUnitCost(want, out int cA, out int cB);
                        if (resA >= cA && resB >= cB)
                        {
                            sink.Train(want);
                            trainIndex = (trainIndex + attempt + 1) % cycle.Length;
                            resA -= cA;
                            resB -= cB;
                            break;
                        }
                    }
                }
            }

            // ── 3) 회복 스킬 ──
            if (resA >= PlaytestRtsSystem.HealCostA && resB >= PlaytestRtsSystem.HealCostB && tick % 45 == 0)
            {
                var injured = new List<int>();
                for (int i = 0; i < rts.Units.Count; i++)
                {
                    var u = rts.Units[i];
                    if (u.OwnerId == playerId && u.Hp > 0 && PlaytestRtsSystem.IsCombatUnit(u.Kind) && u.Hp < u.MaxHp * 7 / 10)
                        injured.Add(u.Id);
                }
                if (injured.Count >= 3)
                    sink.Heal(injured.ToArray());
            }

            // ── 4) 다중 공격 채널(북·남·서·동 외곽 우회로 + 적 멀티 견제 + 중앙 왕좌) 전술 운용 ──
            // Decide()가 15틱 주기이므로 phase도 15의 배수로 맞춰 모든 플레이어(P1~P4)가 균등하게 출격!
            int wavePhase = (playerId - 1) * 15;
            if ((tick + wavePhase) % 60 == 0)
            {
                var idleSquad = new List<int>();
                long sumX = 0, sumY = 0;
                for (int i = 0; i < rts.Units.Count; i++)
                {
                    var u = rts.Units[i];
                    if (u.OwnerId == playerId && u.Hp > 0 && PlaytestRtsSystem.IsCombatUnit(u.Kind) && u.Order == UnitOrder.Idle)
                    {
                        idleSquad.Add(u.Id);
                        sumX += u.Xmm;
                        sumY += u.Ymm;
                    }
                }
                if (idleSquad.Count == 0) return;

                // 4-1) 아군 본진/멀티 방어 최우선
                PlaytestRtsSystem.UnitState threatNearBase = null;
                const long threatR2 = 28_000L * 28_000L;
                for (int bi = 0; bi < myBases.Count && threatNearBase == null; bi++)
                {
                    var b = myBases[bi];
                    for (int i = 0; i < rts.Units.Count; i++)
                    {
                        var e = rts.Units[i];
                        if (e.Hp <= 0 || !PlaytestRtsSystem.IsEnemy(playerId, e.OwnerId)) continue;
                        long dx = e.Xmm - b.Xmm, dy = e.Ymm - b.Ymm;
                        if (dx * dx + dy * dy <= threatR2) { threatNearBase = e; break; }
                    }
                }
                if (threatNearBase != null)
                {
                    sink.AttackMove(idleSquad.ToArray(), threatNearBase.Xmm, threatNearBase.Ymm);
                    return;
                }

                int squadCx = (int)(sumX / idleSquad.Count);
                int squadCy = (int)(sumY / idleSquad.Count);

                // 4-2) 이미 외곽 채널 중간 거점이나 중앙 고지에 도착한 분대는 즉시 가장 가까운 적 본진/멀티로 전진!
                if (IsNearPoint(squadCx, squadCy, 128_000, 26_000, 26_000) ||
                    IsNearPoint(squadCx, squadCy, 128_000, PlaytestRtsSystem.MapHeightMm - 26_000, 26_000) ||
                    IsNearPoint(squadCx, squadCy, 26_000, 128_000, 26_000) ||
                    IsNearPoint(squadCx, squadCy, PlaytestRtsSystem.MapWidthMm - 26_000, 128_000, 26_000) ||
                    IsNearPoint(squadCx, squadCy, 128_000, 128_000, 28_000))
                {
                    var nextEnemyBase = rts.FindNearestEnemyBase(playerId, squadCx, squadCy);
                    if (nextEnemyBase != null)
                    {
                        sink.AttackMove(idleSquad.ToArray(), nextEnemyBase.Xmm, nextEnemyBase.Ymm);
                        return;
                    }
                }

                // 4-3) 새 공격 웨이브 출격: 소규모 분산 투입 대신 적정 전술 편대(초반 4기, 중후반 7~10기)로 외곽 가로/세로 채널·멀티·중앙 순환 공격!
                int minWaveSize = tick < 900 ? 4 : (tick < 2200 ? 7 : 10);
                if (idleSquad.Count >= minWaveSize || (idleSquad.Count >= 3 && (tick + wavePhase) % 180 == 0))
                {
                    int refX = primaryBase != null ? primaryBase.Xmm : ((playerId == 1 || playerId == 3) ? 24_000 : PlaytestRtsSystem.MapWidthMm - 24_000);
                    int refY = primaryBase != null ? primaryBase.Ymm : (playerId <= 2 ? 24_000 : PlaytestRtsSystem.MapHeightMm - 24_000);
                    bool isLeft = refX < PlaytestRtsSystem.MapWidthMm / 2;
                    bool isTop = refY < PlaytestRtsSystem.MapHeightMm / 2;

                    int route = (waveCounter + playerId) % 4;
                    waveCounter++;

                    int targetX, targetY;
                    if (route == 0)
                    {
                        // 북부 또는 남부 외곽 공격 채널로 우회 진입!
                        targetX = 128_000;
                        targetY = isTop ? 26_000 : PlaytestRtsSystem.MapHeightMm - 26_000;
                    }
                    else if (route == 1)
                    {
                        // 서부 또는 동부 외곽 공격 채널로 우회 진입!
                        targetX = isLeft ? 26_000 : PlaytestRtsSystem.MapWidthMm - 26_000;
                        targetY = 128_000;
                    }
                    else if (route == 2)
                    {
                        // 가장 가까운 적 멀티/본진 직접 타격!
                        var enemyBase = rts.FindNearestEnemyBase(playerId, refX, refY);
                        if (enemyBase != null) { targetX = enemyBase.Xmm; targetY = enemyBase.Ymm; }
                        else { targetX = 128_000; targetY = 128_000; }
                    }
                    else
                    {
                        // 중앙 왕좌 고지 장악 (후반 대군이면 바로 적 본진/멀티 진격)
                        var enemyBase = rts.FindNearestEnemyBase(playerId, 128_000, 128_000);
                        if (tick >= 2000 && idleSquad.Count >= 10 && enemyBase != null)
                        {
                            targetX = enemyBase.Xmm;
                            targetY = enemyBase.Ymm;
                        }
                        else
                        {
                            targetX = 128_000 + (isLeft ? -4_000 : 4_000);
                            targetY = 128_000 + (isTop ? -4_000 : 4_000);
                        }
                    }

                    sink.AttackMove(idleSquad.ToArray(), targetX, targetY);
                }
            }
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

        private static int CountWorkersNear(PlaytestRtsSystem rts, int playerId, int xMm, int yMm, int radiusMm)
        {
            long r2 = (long)radiusMm * radiusMm;
            int c = 0;
            for (int i = 0; i < rts.Units.Count; i++)
            {
                var u = rts.Units[i];
                if (u.OwnerId != playerId || u.Hp <= 0 || u.Kind != UnitKind.Worker) continue;
                long dx = u.Xmm - xMm, dy = u.Ymm - yMm;
                if (dx * dx + dy * dy <= r2) c++;
            }
            return c;
        }

        private static PlaytestRtsSystem.UnitState FindFarSpareWorker(PlaytestRtsSystem rts, int playerId, int targetX, int targetY, int minDistMm)
        {
            long minD2 = (long)minDistMm * minDistMm;
            for (int i = 0; i < rts.Units.Count; i++)
            {
                var u = rts.Units[i];
                if (u.OwnerId != playerId || u.Hp <= 0 || u.Kind != UnitKind.Worker) continue;
                if (u.Order != UnitOrder.Gather || u.CarryAmount > 0 || u.GatherWorkTicks > 5) continue;
                long dx = u.Xmm - targetX, dy = u.Ymm - targetY;
                if (dx * dx + dy * dy >= minD2) return u;
            }
            return null;
        }

        public static bool TryFindExpansionSite(PlaytestRtsSystem rts, int playerId, int refXmm, int refYmm, out int outX, out int outY)
        {
            outX = 0; outY = 0;
            long bestD2 = long.MaxValue;
            bool found = false;

            var sites = rts.ExpansionSites;
            for (int i = 0; i < sites.Count; i++)
            {
                var s = sites[i];
                if (!rts.CanPlaceBuilding(UnitKind.Base, s.Xmm, s.Ymm)) continue;

                // 이미 어느 플레이어든 본진이 지어진 자리 제외 + 적 전투 유닛 밀집지 제외
                bool occupied = false;
                for (int uIdx = 0; uIdx < rts.Units.Count; uIdx++)
                {
                    var u = rts.Units[uIdx];
                    if (u.Hp <= 0) continue;
                    long udx = u.Xmm - s.Xmm, udy = u.Ymm - s.Ymm;
                    if (u.Kind == UnitKind.Base && udx * udx + udy * udy <= 18_000L * 18_000L)
                    {
                        occupied = true;
                        break;
                    }
                    if (PlaytestRtsSystem.IsEnemy(playerId, u.OwnerId) && udx * udx + udy * udy <= 22_000L * 22_000L)
                    {
                        occupied = true;
                        break;
                    }
                }
                if (occupied) continue;

                long dx = s.Xmm - refXmm, dy = s.Ymm - refYmm;
                long d2 = dx * dx + dy * dy;
                if (d2 < bestD2)
                {
                    bestD2 = d2;
                    outX = s.Xmm;
                    outY = s.Ymm;
                    found = true;
                }
            }
            return found;
        }

        public static bool TryFindBuildSpot(PlaytestRtsSystem rts, PlaytestRtsSystem.UnitState myBase, UnitKind kind, out int outX, out int outY)
        {
            outX = 0; outY = 0;
            int dirX = myBase.Xmm < PlaytestRtsSystem.MapWidthMm / 2 ? 1 : -1;
            int dirY = myBase.Ymm < PlaytestRtsSystem.MapHeightMm / 2 ? 1 : -1;

            int[,] offsets = kind == UnitKind.Turret
                ? new[,] {
                    { 14_500, 11_500 }, { 11_500, 14_500 }, { 16_500, 3_500 }, { 3_500, 16_500 },
                    { 10_500, 10_500 }, { 13_500, -3_500 }, { -3_500, 13_500 }, { 8_500, 14_500 }
                }
                : new[,] {
                    { 8_500, 2_500 }, { 2_500, 8_500 }, { 14_500, 2_500 }, { 2_500, 14_500 },
                    { 9_500, 9_500 }, { 15_000, -3_500 }, { -3_500, 15_000 }, { 15_500, 9_500 },
                    { 9_500, 15_500 }, { 10_500, -5_500 }, { -5_500, 10_500 }, { 16_500, 16_500 }
                };

            for (int i = 0; i < offsets.GetLength(0); i++)
            {
                int cx = myBase.Xmm + dirX * offsets[i, 0];
                int cy = myBase.Ymm + dirY * offsets[i, 1];
                if (rts.CanPlaceBuilding(kind, cx, cy))
                {
                    outX = cx;
                    outY = cy;
                    return true;
                }
            }
            return false;
        }
    }
}
