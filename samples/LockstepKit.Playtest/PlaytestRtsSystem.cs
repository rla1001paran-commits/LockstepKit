using System;
using System.Collections.Generic;
using LockstepKit.Core;
using LockstepKit.Core.Snapshot;
using LockstepKit.Simulation;
using LockstepKit.Simulation.Commands;
using LockstepKit.Simulation.Deterministic;

namespace LockstepKit.Playtest
{
    public enum UnitKind
    {
        Base = 0,
        Infantry = 1,
        Ranger = 2,
        Heavy = 3,
        Worker = 4,
        Barracks = 5,
        Turret = 6,
    }

    public enum UnitOrder
    {
        Idle = 0,
        Move = 1,
        AttackMove = 2,
        AttackUnit = 3,
        Gather = 4,
        ReturnResource = 5,
        Construct = 6,
    }

    /// <summary>
    /// 1:1:1:1(4인 개인전 FFA) 및 1:1(2인) 지원 결정론적 RTS 시뮬레이션 시스템 (<see cref="ISimSystem"/>).
    /// - 경제/건설: 일꾼(Worker) 광물 채집 → 본영 반납 → 병영(Barracks)/방어 포탑(Turret) 건설 → 병력 생산
    /// - 지형: 평지(Lv1) / 고지대(Lv2, 사거리+1.8m·공격력+30%) / 경사로(오르막 80%·내리막 115%) / 얕은 물(이속 55%) / 깊은 물·절벽 산(통행 불가)
    /// - 길찾기: 정수 기반 고도·절벽 인식 결정론적 8방향 A* (<see cref="TerrainMap"/>)
    /// - 진영 구성: 1:1:1:1 개인전 (P1 파랑 vs P2 빨강 vs P3 시안 vs P4 주황)
    /// </summary>
    public sealed class PlaytestRtsSystem : ISimSystem
    {
        public const int MapWidthMm = TerrainMap.Width * TerrainMap.TileSizeMm;
        public const int MapHeightMm = TerrainMap.Height * TerrainMap.TileSizeMm;
        public const int StartResources = 240;
        public const int HealCost = 40;
        public const int HealAmount = 35;

        public sealed class ResourceNode
        {
            public int Id;
            public int Xmm;
            public int Ymm;
            public int Remaining;
            public int MaxAmount;
            public bool IsRich;
        }

        public sealed class UnitState
        {
            public int Id;
            public int OwnerId;
            public UnitKind Kind;
            public int Xmm;
            public int Ymm;
            public int PrevXmm;
            public int PrevYmm;
            public int RadiusMm;
            public int Hp;
            public int MaxHp;
            public int SpeedPerTickMm;
            public int AttackRangeMm;
            public int AttackDamage;
            public int AttackCooldownTicks;
            public int CooldownLeft;
            public int FacingDeg;         // 0..359 (0=+Z, 90=+X, 180=-Z, 270=-X)
            public int PrevFacingDeg;     // 프레임 보간용
            public int TurnRateDegPerTick;

            public UnitOrder Order;
            public int TargetXmm;
            public int TargetYmm;
            public int TargetUnitId;

            // 경제·건설 상태 (결정론)
            public int CarryAmount;
            public int TargetResourceId;
            public int GatherWorkTicks;
            public bool IsUnderConstruction;
            public int BuildProgress;
            public int BuildTotalTicks;

            // 지형·고도·길찾기 상태 (결정론)
            public bool InShallowWater;
            public int HeightLevel; // 0=물, 1=평지/경사로, 2=고지대
            public List<Int2> Path = new List<Int2>(32);
            public int PathIndex;
            public int NextRepathTick;
            public int StuckTicks;
            public int ProgressAnchorXmm;
            public int ProgressAnchorYmm;
            public int ProgressTicks;
        }

        public struct AttackEffect
        {
            public int FromXmm, FromYmm, ToXmm, ToYmm;
            public int OwnerId;
            public int SpawnTick;
            public bool HighGroundBonus;
        }

        public struct WorkEffect
        {
            public int FromXmm, FromYmm, ToXmm, ToYmm;
            public bool IsBuild;
            public bool IsRich;
            public int SpawnTick;
        }

        public string Name => "PlaytestRtsSystem";
        public int Order => 10;

        public TerrainMap Terrain { get; } = new TerrainMap();

        /// <summary>활성 플레이어 수 (2 = 1v1, 4 = 2v2). 게임 시작 시 명부 길이에 맞춰 설정됩니다.</summary>
        public int ActivePlayerCount { get; set; } = 4;

        private readonly DeterministicRandom _rng;
        private readonly List<UnitState> _units = new List<UnitState>(160);
        private readonly List<ResourceNode> _resourceNodes = new List<ResourceNode>(32);
        private readonly Dictionary<int, int> _resources = new Dictionary<int, int>();
        private readonly List<AttackEffect> _recentEffects = new List<AttackEffect>(64); // 표시 전용
        private readonly List<WorkEffect> _recentWorkEffects = new List<WorkEffect>(64); // 표시 전용
        private int _nextUnitId = 1;
        private int _nextResourceId = 1;
        private int _trainSpawnCursor;
        private int _winnerPlayerId; // 0=진행중, 1~4=최후 생존 플레이어 승, -1=무승부

        public IReadOnlyList<UnitState> Units => _units;
        public IReadOnlyList<ResourceNode> ResourceNodes => _resourceNodes;
        public IReadOnlyList<AttackEffect> RecentEffects => _recentEffects;
        public IReadOnlyList<WorkEffect> RecentWorkEffects => _recentWorkEffects;
        /// <summary>0=진행 중, 1~4=해당 플레이어 승리(1:1:1:1 FFA / 1:1), -1=무승부.</summary>
        public int WinnerPlayerId => _winnerPlayerId;

        public PlaytestRtsSystem(DeterministicRandom rng)
        {
            _rng = rng;
        }

        public static bool IsBuilding(UnitKind kind) => kind == UnitKind.Base || kind == UnitKind.Barracks || kind == UnitKind.Turret;
        public static bool IsCombatUnit(UnitKind kind) => kind == UnitKind.Infantry || kind == UnitKind.Ranger || kind == UnitKind.Heavy;

        public static int GetTeamId(int playerId) => playerId;
        public static bool IsEnemy(int pA, int pB) => pA != pB;

        public int GetResource(int playerId) => _resources.TryGetValue(playerId, out int v) ? v : 0;

        public int CountUnits(int playerId, bool includeBase = false)
        {
            int c = 0;
            for (int i = 0; i < _units.Count; i++)
            {
                var u = _units[i];
                if (u.Hp > 0 && u.OwnerId == playerId && (includeBase || !IsBuilding(u.Kind)))
                    c++;
            }
            return c;
        }

        public int CountUnitsOfKind(int playerId, UnitKind kind, bool completedOnly = false)
        {
            int c = 0;
            for (int i = 0; i < _units.Count; i++)
            {
                var u = _units[i];
                if (u.Hp > 0 && u.OwnerId == playerId && u.Kind == kind && (!completedOnly || !u.IsUnderConstruction))
                    c++;
            }
            return c;
        }

        public int CountTeamUnits(int teamId, bool includeBase = false)
        {
            int c = 0;
            for (int i = 0; i < _units.Count; i++)
            {
                var u = _units[i];
                if (u.Hp > 0 && GetTeamId(u.OwnerId) == teamId && (includeBase || !IsBuilding(u.Kind)))
                    c++;
            }
            return c;
        }

        public static int GetUnitCost(UnitKind kind)
        {
            switch (kind)
            {
                case UnitKind.Worker: return 40;
                case UnitKind.Infantry: return 50;
                case UnitKind.Ranger: return 80;
                case UnitKind.Heavy: return 140;
                case UnitKind.Barracks: return 120;
                case UnitKind.Turret: return 90;
                default: return 0;
            }
        }

        public static int GetBuildingBuildTicks(UnitKind kind)
        {
            switch (kind)
            {
                case UnitKind.Barracks: return 60;
                case UnitKind.Turret: return 45;
                default: return 40;
            }
        }

        public static int GetUnitRadiusMm(UnitKind kind)
        {
            switch (kind)
            {
                case UnitKind.Base: return 2_400;
                case UnitKind.Barracks: return 2_100;
                case UnitKind.Turret: return 1_350;
                case UnitKind.Heavy: return 1_150;
                case UnitKind.Infantry: return 850;
                case UnitKind.Ranger: return 800;
                case UnitKind.Worker: return 720;
                default: return 850;
            }
        }

        public void ResetForSimulation()
        {
            Terrain.BuildDefault2v2RiverMap();
            _units.Clear();
            _resourceNodes.Clear();
            _resources.Clear();
            _recentEffects.Clear();
            _recentWorkEffects.Clear();
            _nextUnitId = 1;
            _nextResourceId = 1;
            _trainSpawnCursor = 0;
            _winnerPlayerId = 0;

            SpawnMapResourceNodes();

            int players = ActivePlayerCount >= 4 ? 4 : 2;
            for (int p = 1; p <= players; p++)
                _resources[p] = StartResources;

            if (players == 2)
            {
                SpawnStartingForce(1, 16_000, 16_000, dirX: 1, dirY: 1);
                SpawnStartingForce(2, MapWidthMm - 16_000, MapHeightMm - 16_000, dirX: -1, dirY: -1);
            }
            else
            {
                // 128x128 4코너 → 중앙 집결 2:2 배치 (Team 0: NW P1, SW P3 vs Team 1: NE P2, SE P4)
                SpawnStartingForce(1, 16_000, 16_000, dirX: 1, dirY: 1);
                SpawnStartingForce(3, 16_000, MapHeightMm - 16_000, dirX: 1, dirY: -1);
                SpawnStartingForce(2, MapWidthMm - 16_000, 16_000, dirX: -1, dirY: 1);
                SpawnStartingForce(4, MapWidthMm - 16_000, MapHeightMm - 16_000, dirX: -1, dirY: -1);
            }
        }

        private void SpawnMapResourceNodes()
        {
            // 4개 모서리 본영 요새 내 일반 광물 지대 (각 본영당 4개 × 1,500)
            AddResourceNode(8_500, 10_500, 1500, false);
            AddResourceNode(11_500, 8_500, 1500, false);
            AddResourceNode(8_500, 15_500, 1500, false);
            AddResourceNode(15_500, 8_500, 1500, false);

            AddResourceNode(119_500, 10_500, 1500, false);
            AddResourceNode(116_500, 8_500, 1500, false);
            AddResourceNode(119_500, 15_500, 1500, false);
            AddResourceNode(112_500, 8_500, 1500, false);

            AddResourceNode(8_500, 117_500, 1500, false);
            AddResourceNode(11_500, 119_500, 1500, false);
            AddResourceNode(8_500, 112_500, 1500, false);
            AddResourceNode(15_500, 119_500, 1500, false);

            AddResourceNode(119_500, 117_500, 1500, false);
            AddResourceNode(116_500, 119_500, 1500, false);
            AddResourceNode(119_500, 112_500, 1500, false);
            AddResourceNode(112_500, 119_500, 1500, false);

            // 정중앙 "왕좌의 고지" 풍부한 황금 광물 4개 (각 2,500 · 1회 채집 30!)
            AddResourceNode(58_500, 64_000, 2500, true);
            AddResourceNode(69_500, 64_000, 2500, true);
            AddResourceNode(64_000, 58_500, 2500, true);
            AddResourceNode(64_000, 69_500, 2500, true);

            // 동·서 전략 포대 언덕 황금 광물 (각 2개 × 2,000)
            AddResourceNode(33_000, 60_500, 2000, true);
            AddResourceNode(33_000, 67_500, 2000, true);
            AddResourceNode(95_000, 60_500, 2000, true);
            AddResourceNode(95_000, 67_500, 2000, true);
        }

        private void AddResourceNode(int xMm, int yMm, int amount, bool isRich)
        {
            _resourceNodes.Add(new ResourceNode
            {
                Id = _nextResourceId++,
                Xmm = xMm,
                Ymm = yMm,
                Remaining = amount,
                MaxAmount = amount,
                IsRich = isRich,
            });
        }

        private void SpawnStartingForce(int playerId, int baseX, int baseY, int dirX, int dirY)
        {
            SpawnUnit(playerId, UnitKind.Base, baseX, baseY);

            // 초기 일꾼 4기 → 가장 가까운 광물 노드로 자동 채집 시작!
            var w1 = SpawnUnit(playerId, UnitKind.Worker, baseX - dirX * 3_200, baseY - dirY * 1_600);
            var w2 = SpawnUnit(playerId, UnitKind.Worker, baseX - dirX * 1_600, baseY - dirY * 3_200);
            var w3 = SpawnUnit(playerId, UnitKind.Worker, baseX - dirX * 3_500, baseY + dirY * 800);
            var w4 = SpawnUnit(playerId, UnitKind.Worker, baseX + dirX * 800, baseY - dirY * 3_500);
            AssignWorkerToNearestResource(w1);
            AssignWorkerToNearestResource(w2);
            AssignWorkerToNearestResource(w3);
            AssignWorkerToNearestResource(w4);

            // 초기 정찰/수비 호위 병력 (보병 2 + 원거리 1)
            SpawnUnit(playerId, UnitKind.Infantry, baseX + dirX * 5_200, baseY + dirY * 2_400);
            SpawnUnit(playerId, UnitKind.Infantry, baseX + dirX * 2_400, baseY + dirY * 5_200);
            SpawnUnit(playerId, UnitKind.Ranger, baseX + dirX * 4_400, baseY + dirY * 4_400);
        }

        public UnitState SpawnUnit(int ownerId, UnitKind kind, int xMm, int yMm, bool underConstruction = false, bool ejectOverlapping = true)
        {
            bool isBldg = IsBuilding(kind);
            // 장애물/깊은 물(유닛은 건물 점유 포함) 위에 스폰되지 않도록 가장 가까운 통행 가능 타일로 보정
            if (!isBldg && !Terrain.IsPassableAtMm(xMm, yMm))
            {
                var safe = Terrain.FindNearestPassableTile(xMm / TerrainMap.TileSizeMm, yMm / TerrainMap.TileSizeMm);
                xMm = safe.X * TerrainMap.TileSizeMm + 500;
                yMm = safe.Y * TerrainMap.TileSizeMm + 500;
            }
            else if (isBldg && !Terrain.IsTerrainPassable(Clamp(xMm / TerrainMap.TileSizeMm, 0, TerrainMap.Width - 1), Clamp(yMm / TerrainMap.TileSizeMm, 0, TerrainMap.Height - 1)))
            {
                var safe = Terrain.FindNearestPassableTile(xMm / TerrainMap.TileSizeMm, yMm / TerrainMap.TileSizeMm);
                xMm = safe.X * TerrainMap.TileSizeMm + 500;
                yMm = safe.Y * TerrainMap.TileSizeMm + 500;
            }
            xMm = Clamp(xMm, 1_500, MapWidthMm - 1_500);
            yMm = Clamp(yMm, 1_500, MapHeightMm - 1_500);

            int hp, speed, range, dmg, cd, radius, turnRate;
            switch (kind)
            {
                case UnitKind.Base:
                    hp = 1400; speed = 0; range = 10_500; dmg = 16; cd = 14; radius = GetUnitRadiusMm(kind); turnRate = 0; break;
                case UnitKind.Barracks:
                    hp = 750; speed = 0; range = 0; dmg = 0; cd = 0; radius = GetUnitRadiusMm(kind); turnRate = 0; break;
                case UnitKind.Turret:
                    hp = 460; speed = 0; range = 11_500; dmg = 19; cd = 12; radius = GetUnitRadiusMm(kind); turnRate = 18; break;
                case UnitKind.Worker:
                    hp = 65; speed = 390; range = 2_600; dmg = 5; cd = 16; radius = GetUnitRadiusMm(kind); turnRate = 24; break;
                case UnitKind.Ranger:
                    hp = 75; speed = 370; range = 10_500; dmg = 11; cd = 14; radius = GetUnitRadiusMm(kind); turnRate = 20; break;
                case UnitKind.Heavy:
                    hp = 260; speed = 280; range = 4_800; dmg = 26; cd = 18; radius = GetUnitRadiusMm(kind); turnRate = 11; break;
                default: // Infantry
                    hp = 115; speed = 420; range = 3_600; dmg = 12; cd = 11; radius = GetUnitRadiusMm(kind); turnRate = 24; break;
            }

            int initFacing = (kind == UnitKind.Base || kind == UnitKind.Barracks) ? 0 : IntAtan2Deg(MapWidthMm / 2 - xMm, MapHeightMm / 2 - yMm);
            int buildTotal = underConstruction ? GetBuildingBuildTicks(kind) : 0;

            var u = new UnitState
            {
                Id = _nextUnitId++,
                OwnerId = ownerId,
                Kind = kind,
                Xmm = xMm,
                Ymm = yMm,
                PrevXmm = xMm,
                PrevYmm = yMm,
                RadiusMm = radius,
                Hp = underConstruction ? Math.Max(20, hp / 10) : hp,
                MaxHp = hp,
                SpeedPerTickMm = speed,
                AttackRangeMm = range,
                AttackDamage = dmg,
                AttackCooldownTicks = cd,
                CooldownLeft = 0,
                FacingDeg = initFacing,
                PrevFacingDeg = initFacing,
                TurnRateDegPerTick = turnRate,
                Order = UnitOrder.Idle,
                TargetXmm = xMm,
                TargetYmm = yMm,
                TargetUnitId = -1,
                TargetResourceId = -1,
                IsUnderConstruction = underConstruction,
                BuildProgress = 0,
                BuildTotalTicks = buildTotal,
                InShallowWater = Terrain.GetTerrainAtMm(xMm, yMm) == TileTerrain.ShallowWater,
                HeightLevel = Terrain.GetHeightAtMm(xMm, yMm),
                ProgressAnchorXmm = xMm,
                ProgressAnchorYmm = yMm,
                ProgressTicks = 0,
            };
            _units.Add(u);

            if (isBldg)
            {
                Terrain.SetBuildingBlocked(u.Xmm, u.Ymm, u.RadiusMm, true);
                if (ejectOverlapping)
                    EjectUnitsFromBuilding(u);
            }
            return u;
        }

        private void EjectUnitsFromBuilding(UnitState bldg)
        {
            for (int i = 0; i < _units.Count; i++)
            {
                var other = _units[i];
                if (other.Id == bldg.Id || other.Hp <= 0 || IsBuilding(other.Kind)) continue;
                int minD = bldg.RadiusMm + other.RadiusMm + 250;
                long dx = other.Xmm - bldg.Xmm;
                long dy = other.Ymm - bldg.Ymm;
                if (dx * dx + dy * dy >= (long)minD * minD) continue;

                var safe = Terrain.FindNearestPassableTile(
                    other.Xmm / TerrainMap.TileSizeMm,
                    other.Ymm / TerrainMap.TileSizeMm,
                    other.HeightLevel,
                    other.Xmm / TerrainMap.TileSizeMm,
                    other.Ymm / TerrainMap.TileSizeMm);
                other.Xmm = Clamp(safe.X * TerrainMap.TileSizeMm + 500, 1_000, MapWidthMm - 1_000);
                other.Ymm = Clamp(safe.Y * TerrainMap.TileSizeMm + 500, 1_000, MapHeightMm - 1_000);
                other.HeightLevel = Terrain.GetHeightAtMm(other.Xmm, other.Ymm);
                other.ProgressAnchorXmm = other.Xmm;
                other.ProgressAnchorYmm = other.Ymm;
                other.ProgressTicks = 0;
                other.Path.Clear();
                other.PathIndex = 0;
                other.NextRepathTick = 0;
            }
        }

        public ResourceNode FindResourceNode(int id)
        {
            for (int i = 0; i < _resourceNodes.Count; i++)
                if (_resourceNodes[i].Id == id) return _resourceNodes[i];
            return null;
        }

        public ResourceNode FindNearestResourceNode(int fromXmm, int fromYmm, int maxDistMm = 220_000, int ownerIdForSafety = 0)
        {
            long maxD2 = (long)maxDistMm * maxDistMm;
            ResourceNode bestSafe = null;
            long bestSafeD2 = maxD2;
            ResourceNode bestAny = null;
            long bestAnyD2 = maxD2;

            for (int i = 0; i < _resourceNodes.Count; i++)
            {
                var n = _resourceNodes[i];
                if (n.Remaining <= 0) continue;
                long dx = n.Xmm - fromXmm;
                long dy = n.Ymm - fromYmm;
                long d2 = dx * dx + dy * dy;
                if (d2 > maxD2) continue;

                if (d2 < bestAnyD2 || (d2 == bestAnyD2 && bestAny != null && n.Id < bestAny.Id))
                {
                    bestAnyD2 = d2;
                    bestAny = n;
                }

                if (ownerIdForSafety > 0 && IsNearEnemyBase(ownerIdForSafety, n.Xmm, n.Ymm))
                    continue;

                if (d2 < bestSafeD2 || (d2 == bestSafeD2 && bestSafe != null && n.Id < bestSafe.Id))
                {
                    bestSafeD2 = d2;
                    bestSafe = n;
                }
            }
            return bestSafe ?? bestAny;
        }

        private bool IsNearEnemyBase(int myPlayerId, int xMm, int yMm)
        {
            const long dangerR2 = 22_000L * 22_000L;
            for (int i = 0; i < _units.Count; i++)
            {
                var u = _units[i];
                if (u.Hp <= 0 || u.Kind != UnitKind.Base || !IsEnemy(myPlayerId, u.OwnerId)) continue;
                long dx = u.Xmm - xMm, dy = u.Ymm - yMm;
                if (dx * dx + dy * dy <= dangerR2) return true;
            }
            return false;
        }

        public bool CanPlaceBuilding(UnitKind kind, int xMm, int yMm)
        {
            if (kind != UnitKind.Barracks && kind != UnitKind.Turret) return false;
            int radius = GetUnitRadiusMm(kind);
            if (xMm < 4_500 || xMm > MapWidthMm - 4_500 || yMm < 4_500 || yMm > MapHeightMm - 4_500)
                return false;

            int baseH = Terrain.GetHeightAtMm(xMm, yMm);
            if (Terrain.GetTerrainAtMm(xMm, yMm) != TileTerrain.Ground) return false;

            int checkR = radius + 700;
            int diagR = checkR * 7 / 10;
            int[] ox = { -checkR, checkR, 0, 0, -diagR, diagR, -diagR, diagR };
            int[] oy = { 0, 0, -checkR, checkR, -diagR, -diagR, diagR, diagR };
            for (int i = 0; i < ox.Length; i++)
            {
                int cx = xMm + ox[i], cy = yMm + oy[i];
                if (Terrain.GetTerrainAtMm(cx, cy) != TileTerrain.Ground) return false;
                if (Terrain.GetHeightAtMm(cx, cy) != baseH) return false;
            }

            for (int i = 0; i < _units.Count; i++)
            {
                var u = _units[i];
                if (u.Hp <= 0 || !IsBuilding(u.Kind)) continue;
                // 가장 큰 중장갑(지름 2.3m)도 건물 사이로 여유롭게 통과할 수 있도록 최소 2.4m 통로 확보
                long minD = radius + u.RadiusMm + 2_400;
                long dx = u.Xmm - xMm, dy = u.Ymm - yMm;
                if (dx * dx + dy * dy < minD * minD) return false;
            }

            for (int i = 0; i < _resourceNodes.Count; i++)
            {
                var n = _resourceNodes[i];
                if (n.Remaining <= 0) continue;
                long minD = radius + 1_900;
                long dx = n.Xmm - xMm, dy = n.Ymm - yMm;
                if (dx * dx + dy * dy < minD * minD) return false;
            }
            return true;
        }

        private void AssignWorkerToNearestResource(UnitState w)
        {
            if (w == null || w.Kind != UnitKind.Worker || w.Hp <= 0) return;
            var myBase = FindBase(w.OwnerId);
            int refX = myBase != null ? myBase.Xmm : w.Xmm;
            int refY = myBase != null ? myBase.Ymm : w.Ymm;
            var node = FindNearestResourceNode(refX, refY, 220_000, w.OwnerId);
            if (node == null)
            {
                w.Order = UnitOrder.Idle;
                return;
            }
            w.Order = UnitOrder.Gather;
            w.TargetResourceId = node.Id;
            w.TargetUnitId = -1;
            w.GatherWorkTicks = 0;
            w.StuckTicks = 0;
            Terrain.FindPath(w.Xmm, w.Ymm, node.Xmm, node.Ymm, w.Path);
            w.PathIndex = 0;
            w.NextRepathTick = 0;
        }

        public UnitState FindUnit(int id)
        {
            for (int i = 0; i < _units.Count; i++)
                if (_units[i].Id == id) return _units[i];
            return null;
        }

        public UnitState FindBase(int ownerId)
        {
            for (int i = 0; i < _units.Count; i++)
                if (_units[i].OwnerId == ownerId && _units[i].Kind == UnitKind.Base && _units[i].Hp > 0)
                    return _units[i];
            return null;
        }

        public UnitState FindNearestEnemyBase(int myPlayerId, int fromXmm, int fromYmm)
        {
            UnitState best = null;
            long bestD2 = long.MaxValue;
            for (int i = 0; i < _units.Count; i++)
            {
                var u = _units[i];
                if (u.Kind != UnitKind.Base || u.Hp <= 0 || !IsEnemy(myPlayerId, u.OwnerId)) continue;
                long dx = u.Xmm - fromXmm;
                long dy = u.Ymm - fromYmm;
                long d2 = dx * dx + dy * dy;
                if (d2 < bestD2 || (d2 == bestD2 && best != null && u.Id < best.Id))
                {
                    bestD2 = d2;
                    best = u;
                }
            }
            return best;
        }

        #region 커맨드 처리 (결정론)

        public void IssueMove(int playerId, int[] unitIds, int targetX, int targetY, bool attackMove)
        {
            if (unitIds == null || unitIds.Length == 0) return;
            targetX = Clamp(targetX, 1_000, MapWidthMm - 1_000);
            targetY = Clamp(targetY, 1_000, MapHeightMm - 1_000);

            int cols = Math.Max(1, IntSqrt(unitIds.Length));
            const int spacing = 2_100;

            for (int i = 0; i < unitIds.Length; i++)
            {
                var u = FindUnit(unitIds[i]);
                if (u == null || u.OwnerId != playerId || u.Hp <= 0 || IsBuilding(u.Kind)) continue;
                int row = i / cols;
                int col = i % cols;
                int ox = (col - cols / 2) * spacing;
                int oy = (row - (unitIds.Length / cols) / 2) * spacing;

                int gx = Clamp(targetX + ox, 1_000, MapWidthMm - 1_000);
                int gy = Clamp(targetY + oy, 1_000, MapHeightMm - 1_000);
                var safeTile = Terrain.FindNearestPassableTile(gx / TerrainMap.TileSizeMm, gy / TerrainMap.TileSizeMm);

                u.Order = attackMove ? UnitOrder.AttackMove : UnitOrder.Move;
                u.TargetXmm = safeTile.X * TerrainMap.TileSizeMm + 500;
                u.TargetYmm = safeTile.Y * TerrainMap.TileSizeMm + 500;
                u.TargetUnitId = -1;
                u.GatherWorkTicks = 0;

                Terrain.FindPath(u.Xmm, u.Ymm, u.TargetXmm, u.TargetYmm, u.Path);
                u.PathIndex = 0;
                u.NextRepathTick = 0;
            }
        }

        public void IssueAttack(int playerId, int[] unitIds, int targetEntityId)
        {
            if (unitIds == null) return;
            var target = FindUnit(targetEntityId);
            if (target == null || target.Hp <= 0 || !IsEnemy(playerId, target.OwnerId)) return;

            for (int i = 0; i < unitIds.Length; i++)
            {
                var u = FindUnit(unitIds[i]);
                if (u == null || u.OwnerId != playerId || u.Hp <= 0 || IsBuilding(u.Kind)) continue;
                u.Order = UnitOrder.AttackUnit;
                u.TargetUnitId = targetEntityId;
                u.GatherWorkTicks = 0;
                Terrain.FindPath(u.Xmm, u.Ymm, target.Xmm, target.Ymm, u.Path);
                u.PathIndex = 0;
                u.NextRepathTick = 0;
            }
        }

        public void IssueStop(int playerId, int[] unitIds)
        {
            if (unitIds == null) return;
            for (int i = 0; i < unitIds.Length; i++)
            {
                var u = FindUnit(unitIds[i]);
                if (u == null || u.OwnerId != playerId || u.Hp <= 0) continue;
                u.Order = UnitOrder.Idle;
                u.TargetUnitId = -1;
                u.GatherWorkTicks = 0;
                u.Path.Clear();
                u.PathIndex = 0;
            }
        }

        public void IssueGather(int playerId, int[] unitIds, int resourceNodeId)
        {
            if (_winnerPlayerId != 0 || unitIds == null || unitIds.Length == 0) return;
            var node = FindResourceNode(resourceNodeId);
            if (node == null || node.Remaining <= 0) return;

            for (int i = 0; i < unitIds.Length; i++)
            {
                var u = FindUnit(unitIds[i]);
                if (u == null || u.OwnerId != playerId || u.Hp <= 0 || u.Kind != UnitKind.Worker) continue;
                u.Order = UnitOrder.Gather;
                u.TargetResourceId = node.Id;
                u.TargetUnitId = -1;
                u.GatherWorkTicks = 0;
                Terrain.FindPath(u.Xmm, u.Ymm, node.Xmm, node.Ymm, u.Path);
                u.PathIndex = 0;
                u.NextRepathTick = 0;
            }
        }

        public void IssueBuild(int playerId, int[] unitIds, int buildingTypeId, int targetXmm, int targetYmm)
        {
            if (_winnerPlayerId != 0) return;
            var kind = (UnitKind)buildingTypeId;
            if (kind != UnitKind.Barracks && kind != UnitKind.Turret) return;

            int cost = GetUnitCost(kind);
            if (GetResource(playerId) < cost) return;
            if (!CanPlaceBuilding(kind, targetXmm, targetYmm)) return;

            var builders = new List<UnitState>(4);
            if (unitIds != null)
            {
                for (int i = 0; i < unitIds.Length; i++)
                {
                    var u = FindUnit(unitIds[i]);
                    if (u != null && u.OwnerId == playerId && u.Hp > 0 && u.Kind == UnitKind.Worker)
                        builders.Add(u);
                }
            }
            if (builders.Count == 0)
            {
                UnitState best = null;
                long bestD2 = long.MaxValue;
                for (int i = 0; i < _units.Count; i++)
                {
                    var u = _units[i];
                    if (u.OwnerId != playerId || u.Hp <= 0 || u.Kind != UnitKind.Worker) continue;
                    long dx = u.Xmm - targetXmm, dy = u.Ymm - targetYmm;
                    long d2 = dx * dx + dy * dy;
                    if (u.Order == UnitOrder.Construct) d2 += 500_000_000L;
                    if (d2 < bestD2) { bestD2 = d2; best = u; }
                }
                if (best != null) builders.Add(best);
            }
            if (builders.Count == 0) return;

            _resources[playerId] = GetResource(playerId) - cost;
            var bldg = SpawnUnit(playerId, kind, targetXmm, targetYmm, underConstruction: true);

            for (int i = 0; i < builders.Count; i++)
            {
                var w = builders[i];
                w.Order = UnitOrder.Construct;
                w.TargetUnitId = bldg.Id;
                w.GatherWorkTicks = 0;
                Terrain.FindPath(w.Xmm, w.Ymm, bldg.Xmm, bldg.Ymm, w.Path);
                w.PathIndex = 0;
                w.NextRepathTick = 0;
            }
        }

        public void IssueConstructAssist(int playerId, int[] unitIds, int buildingId)
        {
            if (_winnerPlayerId != 0 || unitIds == null) return;
            var bldg = FindUnit(buildingId);
            if (bldg == null || bldg.Hp <= 0 || bldg.OwnerId != playerId || !bldg.IsUnderConstruction) return;

            for (int i = 0; i < unitIds.Length; i++)
            {
                var u = FindUnit(unitIds[i]);
                if (u == null || u.OwnerId != playerId || u.Hp <= 0 || u.Kind != UnitKind.Worker) continue;
                u.Order = UnitOrder.Construct;
                u.TargetUnitId = bldg.Id;
                u.GatherWorkTicks = 0;
                Terrain.FindPath(u.Xmm, u.Ymm, bldg.Xmm, bldg.Ymm, u.Path);
                u.PathIndex = 0;
                u.NextRepathTick = 0;
            }
        }

        public void IssueTrain(int playerId, int unitTypeId)
        {
            if (_winnerPlayerId != 0) return;
            var kind = (UnitKind)unitTypeId;
            if (kind != UnitKind.Worker && kind != UnitKind.Infantry && kind != UnitKind.Ranger && kind != UnitKind.Heavy) return;

            int cost = GetUnitCost(kind);
            if (GetResource(playerId) < cost) return;
            if (CountUnits(playerId) >= 32) return;

            UnitState spawner = null;
            if (kind == UnitKind.Worker)
            {
                if (CountUnitsOfKind(playerId, UnitKind.Worker) >= 10) return;
                spawner = FindBase(playerId);
            }
            else
            {
                var barracks = new List<UnitState>(4);
                for (int i = 0; i < _units.Count; i++)
                {
                    var u = _units[i];
                    if (u.OwnerId == playerId && u.Hp > 0 && u.Kind == UnitKind.Barracks && !u.IsUnderConstruction)
                        barracks.Add(u);
                }
                if (barracks.Count == 0) return;
                spawner = barracks[(_trainSpawnCursor++) % barracks.Count];
            }
            if (spawner == null) return;

            _resources[playerId] = GetResource(playerId) - cost;

            int dirX = spawner.Xmm < MapWidthMm / 2 ? 1 : -1;
            int dirY = spawner.Ymm < MapHeightMm / 2 ? 1 : -1;
            int unitRad = GetUnitRadiusMm(kind);
            int spawnDist = spawner.RadiusMm + unitRad + 950;
            int sx = spawner.Xmm + dirX * spawnDist + _rng.Range(-700, 701);
            int sy = spawner.Ymm + dirY * spawnDist + _rng.Range(-700, 701);
            // 절벽 너머·장애물·다른 건물 내부에 스폰되지 않도록 8방향 + 확장 반경 안전 지점 탐색
            if (!IsSafeSpawnSpot(sx, sy, unitRad, spawner.HeightLevel))
            {
                int[,] fallbacks = { { dirX, dirY }, { dirX, 0 }, { 0, dirY }, { -dirX, dirY }, { dirX, -dirY }, { -dirX, 0 }, { 0, -dirY }, { -dirX, -dirY } };
                bool foundSpot = false;
                for (int ring = 0; ring < 2 && !foundSpot; ring++)
                {
                    int dist = spawnDist + ring * 1_200;
                    for (int f = 0; f < fallbacks.GetLength(0); f++)
                    {
                        int fx = spawner.Xmm + fallbacks[f, 0] * dist;
                        int fy = spawner.Ymm + fallbacks[f, 1] * dist;
                        if (IsSafeSpawnSpot(fx, fy, unitRad, spawner.HeightLevel))
                        {
                            sx = fx; sy = fy;
                            foundSpot = true;
                            break;
                        }
                    }
                }
            }
            var spawned = SpawnUnit(playerId, kind, sx, sy);

            if (kind == UnitKind.Worker)
                AssignWorkerToNearestResource(spawned);
        }

        public void IssueHealAbility(int playerId, int[] unitIds)
        {
            if (_winnerPlayerId != 0 || unitIds == null || unitIds.Length == 0) return;
            if (GetResource(playerId) < HealCost) return;

            bool anyHealed = false;
            for (int i = 0; i < unitIds.Length; i++)
            {
                var u = FindUnit(unitIds[i]);
                if (u == null || u.OwnerId != playerId || u.Hp <= 0 || IsBuilding(u.Kind)) continue;
                if (u.Hp < u.MaxHp)
                {
                    u.Hp = Math.Min(u.MaxHp, u.Hp + HealAmount);
                    anyHealed = true;
                }
            }
            if (anyHealed)
                _resources[playerId] = GetResource(playerId) - HealCost;
        }

        #endregion

        #region 틱 업데이트 (20Hz 결정론)

        public void UpdateTick(int tick)
        {
            for (int i = _recentEffects.Count - 1; i >= 0; i--)
                if (tick - _recentEffects[i].SpawnTick > 4) _recentEffects.RemoveAt(i);
            for (int i = _recentWorkEffects.Count - 1; i >= 0; i--)
                if (tick - _recentWorkEffects[i].SpawnTick > 3) _recentWorkEffects.RemoveAt(i);

            if (_winnerPlayerId != 0) return;

            // 1) 최소 기본 수입 (1초 = 20틱마다 +4; 주 수입원은 일꾼 광물 채집!)
            if (tick > 0 && tick % 20 == 0)
            {
                int players = ActivePlayerCount >= 4 ? 4 : 2;
                for (int p = 1; p <= players; p++)
                    _resources[p] = GetResource(p) + 4;
            }

            // 2) 이전 위치·회전 저장 & 쿨다운 감소 & 현재 지형·고도 상태 갱신
            for (int i = 0; i < _units.Count; i++)
            {
                var u = _units[i];
                u.PrevXmm = u.Xmm;
                u.PrevYmm = u.Ymm;
                u.PrevFacingDeg = u.FacingDeg;
                if (u.CooldownLeft > 0) u.CooldownLeft--;
                u.InShallowWater = Terrain.GetTerrainAtMm(u.Xmm, u.Ymm) == TileTerrain.ShallowWater;
                u.HeightLevel = Terrain.GetHeightAtMm(u.Xmm, u.Ymm);
            }

            // 3) 유닛·건물 행동 (채집 / 반납 / 건설 / A* 경로 추종 / 고지대 팀 전투)
            for (int i = 0; i < _units.Count; i++)
            {
                var u = _units[i];
                if (u.Hp <= 0 || u.IsUnderConstruction) continue;
                if (u.Kind == UnitKind.Barracks) continue;

                if (u.Kind == UnitKind.Worker && u.Order == UnitOrder.Gather)
                {
                    UpdateWorkerGather(u, tick);
                    continue;
                }
                if (u.Kind == UnitKind.Worker && u.Order == UnitOrder.ReturnResource)
                {
                    UpdateWorkerReturn(u, tick);
                    continue;
                }
                if (u.Kind == UnitKind.Worker && u.Order == UnitOrder.Construct)
                {
                    UpdateWorkerConstruct(u, tick);
                    continue;
                }

                if (u.Order == UnitOrder.AttackUnit)
                {
                    var target = FindUnit(u.TargetUnitId);
                    if (target == null || target.Hp <= 0)
                    {
                        u.Order = UnitOrder.Idle;
                        u.TargetUnitId = -1;
                        u.Path.Clear();
                    }
                    else if (IsInAttackRange(u, target))
                    {
                        TryAttack(u, target, tick);
                    }
                    else if (!IsBuilding(u.Kind))
                    {
                        ChaseWithPathfinding(u, target.Xmm, target.Ymm, tick);
                    }
                    continue;
                }

                if (u.Order == UnitOrder.Move)
                {
                    if (u.PathIndex >= u.Path.Count && tick >= u.NextRepathTick && !HasClearLine(u.Xmm, u.Ymm, u.TargetXmm, u.TargetYmm, u.RadiusMm))
                    {
                        Terrain.FindPath(u.Xmm, u.Ymm, u.TargetXmm, u.TargetYmm, u.Path);
                        u.PathIndex = 0;
                        u.NextRepathTick = tick + 20;
                    }
                    if (FollowPathOrDirect(u, u.TargetXmm, u.TargetYmm, tick))
                    {
                        u.Order = UnitOrder.Idle;
                        u.Path.Clear();
                        u.StuckTicks = 0;
                        u.ProgressTicks = 0;
                    }
                    continue;
                }

                if (u.AttackDamage <= 0) continue;
                bool isStaticDefense = (u.Kind == UnitKind.Base || u.Kind == UnitKind.Turret);
                int scanRange = isStaticDefense
                    ? (u.AttackRangeMm + 1_800)
                    : (u.Kind == UnitKind.Worker ? 5_000 : Math.Max(u.AttackRangeMm + 5_500, 11_000));
                var enemy = FindNearestEnemy(u, scanRange);
                if (enemy != null)
                {
                    if (IsInAttackRange(u, enemy))
                        TryAttack(u, enemy, tick);
                    else if (!isStaticDefense)
                        ChaseWithPathfinding(u, enemy.Xmm, enemy.Ymm, tick);
                }
                else if (u.Order == UnitOrder.AttackMove)
                {
                    if (u.PathIndex >= u.Path.Count && tick >= u.NextRepathTick)
                    {
                        Terrain.FindPath(u.Xmm, u.Ymm, u.TargetXmm, u.TargetYmm, u.Path);
                        u.PathIndex = 0;
                        u.NextRepathTick = tick + 20;
                    }
                    if (FollowPathOrDirect(u, u.TargetXmm, u.TargetYmm, tick))
                    {
                        u.Order = UnitOrder.Idle;
                        u.Path.Clear();
                        u.StuckTicks = 0;
                        u.ProgressTicks = 0;
                    }
                }
            }

            // 4) 지형 준수 결정론적 유닛 분리 (건물 고정 · 깊은 물/장애물/절벽 침범 방지)
            ApplySeparation();

            // 5) 사망 유닛 정리 (건물 점유 해제 포함) & 최후 생존자(1:1:1:1 FFA / 1:1) 승패 판정
            for (int i = _units.Count - 1; i >= 0; i--)
            {
                if (_units[i].Hp <= 0)
                {
                    if (IsBuilding(_units[i].Kind))
                        Terrain.SetBuildingBlocked(_units[i].Xmm, _units[i].Ymm, _units[i].RadiusMm, false);
                    _units.RemoveAt(i);
                }
            }

            int aliveBases = 0;
            int lastAliveOwner = -1;
            for (int i = 0; i < _units.Count; i++)
            {
                var u = _units[i];
                if (u.Kind != UnitKind.Base || u.Hp <= 0) continue;
                aliveBases++;
                lastAliveOwner = u.OwnerId;
            }

            if (aliveBases == 1) _winnerPlayerId = lastAliveOwner;
            else if (aliveBases == 0) _winnerPlayerId = -1;
        }

        private void UpdateWorkerGather(UnitState u, int tick)
        {
            if (u.CarryAmount > 0)
            {
                u.Order = UnitOrder.ReturnResource;
                return;
            }

            var node = FindResourceNode(u.TargetResourceId);
            if (node == null || node.Remaining <= 0)
            {
                // 본영 광물이 고갈되면 맵 전역(측면 포대 언덕 · 중앙 왕좌 고지 멀티)에서 가장 가까운 안전 광물로 자동 이동!
                var myBase = FindBase(u.OwnerId);
                int refX = myBase != null ? myBase.Xmm : u.Xmm;
                int refY = myBase != null ? myBase.Ymm : u.Ymm;
                node = FindNearestResourceNode(refX, refY, 220_000, u.OwnerId);
                if (node == null)
                {
                    u.Order = UnitOrder.Idle;
                    u.TargetResourceId = -1;
                    return;
                }
                u.TargetResourceId = node.Id;
                u.StuckTicks = 0;
                Terrain.FindPath(u.Xmm, u.Ymm, node.Xmm, node.Ymm, u.Path);
                u.PathIndex = 0;
                u.NextRepathTick = tick + 20;
            }

            long dx = node.Xmm - u.Xmm;
            long dy = node.Ymm - u.Ymm;
            long reach = u.RadiusMm + 2_550;
            if (dx * dx + dy * dy <= reach * reach)
            {
                TurnTowards(u, dx, dy);
                u.StuckTicks = 0;
                u.ProgressTicks = 0;
                u.ProgressAnchorXmm = u.Xmm;
                u.ProgressAnchorYmm = u.Ymm;
                u.GatherWorkTicks++;
                if (tick % 3 == 0)
                {
                    _recentWorkEffects.Add(new WorkEffect
                    {
                        FromXmm = u.Xmm,
                        FromYmm = u.Ymm,
                        ToXmm = node.Xmm,
                        ToYmm = node.Ymm,
                        IsBuild = false,
                        IsRich = node.IsRich,
                        SpawnTick = tick,
                    });
                }

                if (u.GatherWorkTicks >= 20)
                {
                    int yield = node.IsRich ? 30 : 20;
                    int taken = Math.Min(yield, node.Remaining);
                    node.Remaining -= taken;
                    u.CarryAmount = taken;
                    u.GatherWorkTicks = 0;
                    u.Order = UnitOrder.ReturnResource;
                    u.StuckTicks = 0;

                    var myBase = FindBase(u.OwnerId);
                    if (myBase != null)
                    {
                        Terrain.FindPath(u.Xmm, u.Ymm, myBase.Xmm, myBase.Ymm, u.Path);
                        u.PathIndex = 0;
                        u.NextRepathTick = tick + 20;
                    }
                }
            }
            else
            {
                ChaseWithPathfinding(u, node.Xmm, node.Ymm, tick);
            }
        }

        private void UpdateWorkerReturn(UnitState u, int tick)
        {
            var myBase = FindBase(u.OwnerId);
            if (myBase == null || myBase.Hp <= 0)
            {
                u.Order = UnitOrder.Idle;
                return;
            }

            long dx = myBase.Xmm - u.Xmm;
            long dy = myBase.Ymm - u.Ymm;
            long dropReach = u.RadiusMm + myBase.RadiusMm + 2_100;
            if (dx * dx + dy * dy <= dropReach * dropReach)
            {
                u.StuckTicks = 0;
                u.ProgressTicks = 0;
                u.ProgressAnchorXmm = u.Xmm;
                u.ProgressAnchorYmm = u.Ymm;
                if (u.CarryAmount > 0)
                {
                    _resources[u.OwnerId] = GetResource(u.OwnerId) + u.CarryAmount;
                    u.CarryAmount = 0;
                }
                u.Order = UnitOrder.Gather;
                var node = FindResourceNode(u.TargetResourceId);
                if (node == null || node.Remaining <= 0)
                    node = FindNearestResourceNode(myBase.Xmm, myBase.Ymm, 220_000, u.OwnerId);
                if (node != null)
                {
                    u.TargetResourceId = node.Id;
                    Terrain.FindPath(u.Xmm, u.Ymm, node.Xmm, node.Ymm, u.Path);
                    u.PathIndex = 0;
                    u.NextRepathTick = tick + 20;
                }
                else
                {
                    u.Order = UnitOrder.Idle;
                }
            }
            else
            {
                ChaseWithPathfinding(u, myBase.Xmm, myBase.Ymm, tick);
            }
        }

        private void UpdateWorkerConstruct(UnitState u, int tick)
        {
            var bldg = FindUnit(u.TargetUnitId);
            if (bldg == null || bldg.Hp <= 0 || !bldg.IsUnderConstruction)
            {
                AssignWorkerToNearestResource(u);
                return;
            }

            long dx = bldg.Xmm - u.Xmm;
            long dy = bldg.Ymm - u.Ymm;
            long buildReach = u.RadiusMm + bldg.RadiusMm + 2_100;
            if (dx * dx + dy * dy <= buildReach * buildReach)
            {
                TurnTowards(u, dx, dy);
                u.StuckTicks = 0;
                u.ProgressTicks = 0;
                u.ProgressAnchorXmm = u.Xmm;
                u.ProgressAnchorYmm = u.Ymm;
                bldg.BuildProgress++;
                int hpGain = Math.Max(1, (bldg.MaxHp * 9 / 10) / Math.Max(1, bldg.BuildTotalTicks));
                bldg.Hp = Math.Min(bldg.MaxHp, bldg.Hp + hpGain);

                if (tick % 2 == 0)
                {
                    _recentWorkEffects.Add(new WorkEffect
                    {
                        FromXmm = u.Xmm,
                        FromYmm = u.Ymm,
                        ToXmm = bldg.Xmm,
                        ToYmm = bldg.Ymm,
                        IsBuild = true,
                        IsRich = false,
                        SpawnTick = tick,
                    });
                }

                if (bldg.BuildProgress >= bldg.BuildTotalTicks)
                {
                    bldg.IsUnderConstruction = false;
                    bldg.BuildProgress = bldg.BuildTotalTicks;
                    bldg.Hp = Math.Min(bldg.MaxHp, bldg.Hp + bldg.MaxHp / 5);
                    AssignWorkerToNearestResource(u);
                }
            }
            else
            {
                ChaseWithPathfinding(u, bldg.Xmm, bldg.Ymm, tick);
            }
        }

        private void ChaseWithPathfinding(UnitState u, int targetXmm, int targetYmm, int tick)
        {
            // 직선상에 장애물/깊은 물/절벽/건물이 없고 끼임/진전정체 상태가 아니면 직접 추격
            if (u.StuckTicks < 4 && u.ProgressTicks < 18 && HasClearLine(u.Xmm, u.Ymm, targetXmm, targetYmm, u.RadiusMm))
            {
                MoveStepWithTerrain(u, targetXmm, targetYmm, tick);
                return;
            }

            if (tick >= u.NextRepathTick || u.PathIndex >= u.Path.Count)
            {
                Terrain.FindPath(u.Xmm, u.Ymm, targetXmm, targetYmm, u.Path);
                u.PathIndex = 0;
                u.NextRepathTick = tick + 25;
            }
            FollowPathOrDirect(u, targetXmm, targetYmm, tick);
        }

        private bool FollowPathOrDirect(UnitState u, int finalXmm, int finalYmm, int tick)
        {
            if (u.Path.Count > 0 && u.PathIndex < u.Path.Count)
            {
                // 전방 웨이포인트 선행 전환(Lookahead): 타일 중심마다 꺾이지 않고 경사로를 매끄럽게 통과
                if (u.PathIndex + 1 < u.Path.Count)
                {
                    var curWp = u.Path[u.PathIndex];
                    long cdx = (curWp.X * TerrainMap.TileSizeMm + 500) - u.Xmm;
                    long cdy = (curWp.Y * TerrainMap.TileSizeMm + 500) - u.Ymm;
                    if (cdx * cdx + cdy * cdy <= 1_700L * 1_700L)
                    {
                        var nxtWp = u.Path[u.PathIndex + 1];
                        int nwx = nxtWp.X * TerrainMap.TileSizeMm + 500;
                        int nwy = nxtWp.Y * TerrainMap.TileSizeMm + 500;
                        if (HasClearLine(u.Xmm, u.Ymm, nwx, nwy, u.RadiusMm))
                            u.PathIndex++;
                    }
                }

                var wp = u.Path[u.PathIndex];
                int wx = wp.X * TerrainMap.TileSizeMm + 500;
                int wy = wp.Y * TerrainMap.TileSizeMm + 500;
                if (MoveStepWithTerrain(u, wx, wy, tick))
                {
                    u.PathIndex++;
                    return u.PathIndex >= u.Path.Count;
                }
                // 웨이포인트 근처(2.1m 이내)에서 혼잡으로 오래 막히면 같은 고도일 때만 다음 웨이포인트로 진행 (절벽 건너뛰기 방지)
                if ((u.StuckTicks >= 8 || u.ProgressTicks >= 20) && Terrain.GetHeight(wp.X, wp.Y) == u.HeightLevel)
                {
                    long wdx = wx - u.Xmm, wdy = wy - u.Ymm;
                    if (wdx * wdx + wdy * wdy <= 2_100L * 2_100L)
                    {
                        u.PathIndex++;
                        u.StuckTicks = 0;
                        return u.PathIndex >= u.Path.Count;
                    }
                }
                return false;
            }

            if (MoveStepWithTerrain(u, finalXmm, finalYmm, tick))
                return true;

            // 목적지 부근(4.2m 이내)에 이미 밀집해 1초 이상 멈춰 있으면 도착 처리해 제자리 맴돌기 방지
            if (u.StuckTicks >= 20 && (u.Order == UnitOrder.Move || u.Order == UnitOrder.AttackMove))
            {
                long fdx = finalXmm - u.Xmm, fdy = finalYmm - u.Ymm;
                if (fdx * fdx + fdy * fdy <= 4_200L * 4_200L)
                    return true;
            }
            return false;
        }

        private bool IsSafeSpawnSpot(int xMm, int yMm, int unitRadiusMm, int expectedHeight)
        {
            if (!Terrain.IsPassableAtMm(xMm, yMm)) return false;
            if (Terrain.GetHeightAtMm(xMm, yMm) != expectedHeight) return false;
            for (int i = 0; i < _units.Count; i++)
            {
                var b = _units[i];
                if (b.Hp <= 0 || !IsBuilding(b.Kind)) continue;
                int minD = b.RadiusMm + unitRadiusMm + 150;
                long dx = xMm - b.Xmm, dy = yMm - b.Ymm;
                if (dx * dx + dy * dy < (long)minD * minD) return false;
            }
            return true;
        }

        private bool IsBlockedByBuilding(UnitState mover, int nextX, int nextY)
        {
            int effUnitR = Math.Min(mover.RadiusMm, 700);
            for (int i = 0; i < _units.Count; i++)
            {
                var b = _units[i];
                if (b.Id == mover.Id || b.Hp <= 0 || !IsBuilding(b.Kind)) continue;
                int minD = b.RadiusMm + effUnitR - 200;
                long minD2 = (long)minD * minD;
                long ndx = nextX - b.Xmm, ndy = nextY - b.Ymm;
                long nextD2 = ndx * ndx + ndy * ndy;
                if (nextD2 >= minD2) continue;

                // 이미 건물과 겹쳐 있는 경우 바깥으로 빠져나오는 이동은 허용
                long cdx = mover.Xmm - b.Xmm, cdy = mover.Ymm - b.Ymm;
                long curD2 = cdx * cdx + cdy * cdy;
                if (nextD2 < curD2) return true;
            }
            return false;
        }

        private bool TryCommitStep(UnitState u, int nx, int ny)
        {
            nx = Clamp(nx, 600, MapWidthMm - 600);
            ny = Clamp(ny, 600, MapHeightMm - 600);
            if (!Terrain.CanStepBetweenMm(u.Xmm, u.Ymm, nx, ny)) return false;
            if (IsBlockedByBuilding(u, nx, ny)) return false;
            u.Xmm = nx;
            u.Ymm = ny;
            u.HeightLevel = Terrain.GetHeightAtMm(u.Xmm, u.Ymm);
            return true;
        }

        private bool MoveStepWithTerrain(UnitState u, int tx, int ty, int tick)
        {
            if (u.SpeedPerTickMm <= 0) return true;

            int startX = u.Xmm, startY = u.Ymm;
            long dx = tx - u.Xmm;
            long dy = ty - u.Ymm;
            TurnTowards(u, dx, dy);

            int speedPct = Terrain.GetDirectionalSpeedPercent(u.Xmm, u.Ymm, dx, dy);
            u.InShallowWater = Terrain.GetTerrainAtMm(u.Xmm, u.Ymm) == TileTerrain.ShallowWater;
            int step = Math.Max(40, u.SpeedPerTickMm * speedPct / 100);

            long distSq = dx * dx + dy * dy;
            if (distSq <= (long)step * step)
            {
                if (TryCommitStep(u, tx, ty))
                {
                    u.StuckTicks = 0;
                    return true;
                }
                u.StuckTicks++;
                u.Path.Clear();
                u.PathIndex = 0;
                u.NextRepathTick = 0;
                return false;
            }

            int dist = IntSqrt(distSq);
            if (dist <= 0) return true;

            int vx = (int)(dx * step / dist);
            int vy = (int)(dy * step / dist);

            // 1) 직진 이동 → 2) 축 슬라이딩 → 3) 건물·절벽 모서리 접선(90° 회전) 우회 슬라이딩
            bool moved = TryCommitStep(u, u.Xmm + vx, u.Ymm + vy);
            if (!moved)
            {
                // 결정론적 시계/반시계 접선 방향 (50틱 동안 일관 유지해 좌우 왕복 진동 방지)
                bool cw = ((u.Id + (tick / 50)) & 1) == 0;
                int sx1 = cw ? -vy : vy;
                int sy1 = cw ? vx : -vx;
                int sx2 = -sx1;
                int sy2 = -sy1;

                moved = TryCommitStep(u, u.Xmm + (vx + sx1) * 7 / 10, u.Ymm + (vy + sy1) * 7 / 10)
                     || TryCommitStep(u, u.Xmm + (vx + sx2) * 7 / 10, u.Ymm + (vy + sy2) * 7 / 10)
                     || TryCommitStep(u, u.Xmm + sx1, u.Ymm + sy1)
                     || TryCommitStep(u, u.Xmm + sx2, u.Ymm + sy2)
                     || TryCommitStep(u, u.Xmm + vx, u.Ymm)
                     || TryCommitStep(u, u.Xmm, u.Ymm + vy);
            }

            int movedManh = Math.Abs(u.Xmm - startX) + Math.Abs(u.Ymm - startY);
            if (moved && movedManh >= 40)
            {
                u.StuckTicks = 0;
            }
            else
            {
                u.StuckTicks++;
                if (u.StuckTicks >= 6)
                {
                    // 현재 타일 중앙으로 미세 정렬해 절벽 코너 걸림 해제 + 즉시 A* 재탐색 유도
                    int centerX = (u.Xmm / TerrainMap.TileSizeMm) * TerrainMap.TileSizeMm + 500;
                    int centerY = (u.Ymm / TerrainMap.TileSizeMm) * TerrainMap.TileSizeMm + 500;
                    int cdx = Clamp(centerX - u.Xmm, -step / 2, step / 2);
                    int cdy = Clamp(centerY - u.Ymm, -step / 2, step / 2);
                    if (cdx != 0 || cdy != 0) TryCommitStep(u, u.Xmm + cdx, u.Ymm + cdy);

                    u.Path.Clear();
                    u.PathIndex = 0;
                    u.NextRepathTick = 0;
                }
            }

            // ★ 순진전 거리 기반 진동/영구끼임 감지기 (좌우로 맴돌기만 하며 제자리에 묶인 경우 확실히 탈출!)
            int netAnchorDist = Math.Abs(u.Xmm - u.ProgressAnchorXmm) + Math.Abs(u.Ymm - u.ProgressAnchorYmm);
            if (netAnchorDist >= 1_400)
            {
                u.ProgressAnchorXmm = u.Xmm;
                u.ProgressAnchorYmm = u.Ymm;
                u.ProgressTicks = 0;
            }
            else
            {
                u.ProgressTicks++;
                if (u.ProgressTicks == 24)
                {
                    // 1.2초 동안 1.4m 순진전 실패 → 직선 우회 중단 및 즉시 A* 재탐색
                    u.Path.Clear();
                    u.PathIndex = 0;
                    u.NextRepathTick = 0;
                }
                else if (u.ProgressTicks >= 48)
                {
                    // 2.4초 이상 정체 → 동일 고도의 가장 가까운 개방 타일 방향으로 1스텝 탈출 정렬 + 재탐색
                    int curTx = Clamp(u.Xmm / TerrainMap.TileSizeMm, 0, TerrainMap.Width - 1);
                    int curTy = Clamp(u.Ymm / TerrainMap.TileSizeMm, 0, TerrainMap.Height - 1);
                    int goalTx = Clamp(tx / TerrainMap.TileSizeMm, 0, TerrainMap.Width - 1);
                    int goalTy = Clamp(ty / TerrainMap.TileSizeMm, 0, TerrainMap.Height - 1);
                    var escapeTile = Terrain.FindNearestPassableTile(curTx, curTy, u.HeightLevel, goalTx, goalTy);
                    int ex = escapeTile.X * TerrainMap.TileSizeMm + 500;
                    int ey = escapeTile.Y * TerrainMap.TileSizeMm + 500;
                    int edx = Clamp(ex - u.Xmm, -step, step);
                    int edy = Clamp(ey - u.Ymm, -step, step);
                    if (edx != 0 || edy != 0)
                        TryCommitStep(u, u.Xmm + edx, u.Ymm + edy);

                    u.Path.Clear();
                    u.PathIndex = 0;
                    u.NextRepathTick = 0;
                    u.ProgressAnchorXmm = u.Xmm;
                    u.ProgressAnchorYmm = u.Ymm;
                    u.ProgressTicks = 16; // 탈출 직후 아군 분리 임시 완화 유지
                }
            }
            return false;
        }

        /// <summary>두 지점 사이를 정수 샘플링해 장애물·깊은 물·수직 절벽·건물이 없는지 빠르게 확인합니다.</summary>
        private bool HasClearLine(int x0, int y0, int x1, int y1, int moverRadiusMm = 0)
        {
            int dx = x1 - x0;
            int dy = y1 - y0;
            int steps = Math.Max(Math.Abs(dx), Math.Abs(dy)) / 600;
            if (steps <= 1) return Terrain.CanStepBetweenMm(x0, y0, x1, y1);
            if (steps > 16) return false; // 먼 거리는 A* 위임

            int prevTx = Clamp(x0 / TerrainMap.TileSizeMm, 0, TerrainMap.Width - 1);
            int prevTy = Clamp(y0 / TerrainMap.TileSizeMm, 0, TerrainMap.Height - 1);

            for (int i = 1; i <= steps; i++)
            {
                int px = x0 + dx * i / steps;
                int py = y0 + dy * i / steps;
                if (!Terrain.IsPassableAtMm(px, py)) return false;

                // 중간 경로가 건물의 충돌 원에 걸치면 직선 스킵 금지 → A* 우회
                if (moverRadiusMm > 0 && i < steps)
                {
                    for (int bIdx = 0; bIdx < _units.Count; bIdx++)
                    {
                        var b = _units[bIdx];
                        if (b.Hp <= 0 || !IsBuilding(b.Kind)) continue;
                        int blockR = b.RadiusMm + Math.Min(moverRadiusMm, 700) - 150;
                        long bdx = px - b.Xmm, bdy = py - b.Ymm;
                        if (bdx * bdx + bdy * bdy < (long)blockR * blockR)
                            return false;
                    }
                }

                int tx = Clamp(px / TerrainMap.TileSizeMm, 0, TerrainMap.Width - 1);
                int ty = Clamp(py / TerrainMap.TileSizeMm, 0, TerrainMap.Height - 1);
                if (tx != prevTx || ty != prevTy)
                {
                    if (!Terrain.CanStepBetween(prevTx, prevTy, tx, ty)) return false;
                    if (tx != prevTx && ty != prevTy &&
                        (!Terrain.CanStepBetween(prevTx, prevTy, tx, prevTy) || !Terrain.CanStepBetween(tx, prevTy, tx, ty) ||
                         !Terrain.CanStepBetween(prevTx, prevTy, prevTx, ty) || !Terrain.CanStepBetween(prevTx, ty, tx, ty)))
                        return false;
                    prevTx = tx;
                    prevTy = ty;
                }
            }
            return true;
        }

        private bool IsInAttackRange(UnitState a, UnitState b)
        {
            long dx = a.Xmm - b.Xmm;
            long dy = a.Ymm - b.Ymm;
            long r = a.AttackRangeMm + b.RadiusMm;
            // 고지대 사거리 보너스 (+1.8m)
            if (a.HeightLevel > b.HeightLevel)
                r += 1_800;
            return dx * dx + dy * dy <= r * r;
        }

        private void TryAttack(UnitState attacker, UnitState target, int tick)
        {
            // 사격 대기 중에도 적을 향해 차체/포신 회전
            TurnTowards(attacker, (long)target.Xmm - attacker.Xmm, (long)target.Ymm - attacker.Ymm);
            attacker.ProgressTicks = 0;
            attacker.ProgressAnchorXmm = attacker.Xmm;
            attacker.ProgressAnchorYmm = attacker.Ymm;

            if (attacker.CooldownLeft > 0) return;
            attacker.CooldownLeft = attacker.AttackCooldownTicks;

            int variance = _rng.Range(-2, 3);
            int dmg = Math.Max(1, attacker.AttackDamage + variance);

            // 고도 전투 보정 (100% 정수 결정론): 고지대 +30%, 저지대→고지대 -25%
            bool highGround = attacker.HeightLevel > target.HeightLevel;
            if (highGround)
                dmg = dmg * 130 / 100;
            else if (attacker.HeightLevel < target.HeightLevel)
                dmg = Math.Max(1, dmg * 75 / 100);

            target.Hp = Math.Max(0, target.Hp - dmg);

            if (target.Hp == 0 && target.Kind != UnitKind.Base)
                _resources[attacker.OwnerId] = GetResource(attacker.OwnerId) + 25;

            _recentEffects.Add(new AttackEffect
            {
                FromXmm = attacker.Xmm,
                FromYmm = attacker.Ymm,
                ToXmm = target.Xmm,
                ToYmm = target.Ymm,
                OwnerId = attacker.OwnerId,
                SpawnTick = tick,
                HighGroundBonus = highGround,
            });
        }

        private UnitState FindNearestEnemy(UnitState self, int maxRangeMm)
        {
            long bestDistSq = (long)maxRangeMm * maxRangeMm;
            UnitState best = null;

            for (int i = 0; i < _units.Count; i++)
            {
                var other = _units[i];
                if (other.Hp <= 0 || !IsEnemy(self.OwnerId, other.OwnerId)) continue;
                long dx = other.Xmm - self.Xmm;
                long dy = other.Ymm - self.Ymm;
                long d2 = dx * dx + dy * dy;
                if (d2 < bestDistSq || (d2 == bestDistSq && best != null && other.Id < best.Id))
                {
                    bestDistSq = d2;
                    best = other;
                }
            }
            return best;
        }

        private static bool IsWorkerIgnoringUnitCollision(UnitState u)
            => u.Kind == UnitKind.Worker && (u.Order == UnitOrder.Gather || u.Order == UnitOrder.ReturnResource);

        private void ApplySeparation()
        {
            int n = _units.Count;
            for (int i = 0; i < n; i++)
            {
                var a = _units[i];
                if (a.Hp <= 0) continue;
                bool aBldg = IsBuilding(a.Kind);
                bool aNoCol = !aBldg && IsWorkerIgnoringUnitCollision(a);
                for (int j = i + 1; j < n; j++)
                {
                    var b = _units[j];
                    if (b.Hp <= 0) continue;
                    bool bBldg = IsBuilding(b.Kind);
                    if (aBldg && bBldg) continue;

                    // 채집·반납 중인 일꾼은 다른 유닛과 충돌하지 않음 (미네랄 워킹)
                    if (!aBldg && !bBldg && (aNoCol || IsWorkerIgnoringUnitCollision(b)))
                        continue;

                    // 아군끼리 좁은 통로에서 정체(ProgressTicks >= 16) 중이면 일시 통과 허용해 교착 방지
                    if (!aBldg && !bBldg && !IsEnemy(a.OwnerId, b.OwnerId) && (a.ProgressTicks >= 16 || b.ProgressTicks >= 16))
                        continue;

                    int minDist = a.RadiusMm + b.RadiusMm;
                    int maxPush = 180;
                    // 아군 이동 부대끼리는 경사로·통로 병목 완화를 위해 부드러운 간격 적용
                    if (!aBldg && !bBldg && !IsEnemy(a.OwnerId, b.OwnerId) && a.Order != UnitOrder.Idle && b.Order != UnitOrder.Idle)
                    {
                        minDist = minDist * 70 / 100;
                        maxPush = 85;
                    }

                    long dx = a.Xmm - b.Xmm;
                    long dy = a.Ymm - b.Ymm;
                    long d2 = dx * dx + dy * dy;
                    if (d2 >= (long)minDist * minDist) continue;

                    int d = d2 == 0 ? 1 : IntSqrt(d2);
                    int push = Math.Min(maxPush, (minDist - d) / 2 + 1);
                    int px = d2 == 0 ? push : (int)(dx * push / d);
                    int py = d2 == 0 ? 0 : (int)(dy * push / d);

                    if (!aBldg)
                    {
                        int anx = Clamp(a.Xmm + px, 600, MapWidthMm - 600);
                        int any = Clamp(a.Ymm + py, 600, MapHeightMm - 600);
                        if (Terrain.CanStepBetweenMm(a.Xmm, a.Ymm, anx, any) && !IsBlockedByBuilding(a, anx, any))
                        {
                            a.Xmm = anx;
                            a.Ymm = any;
                            a.HeightLevel = Terrain.GetHeightAtMm(a.Xmm, a.Ymm);
                        }
                    }

                    if (!bBldg)
                    {
                        int bnx = Clamp(b.Xmm - px, 600, MapWidthMm - 600);
                        int bny = Clamp(b.Ymm - py, 600, MapHeightMm - 600);
                        if (Terrain.CanStepBetweenMm(b.Xmm, b.Ymm, bnx, bny) && !IsBlockedByBuilding(b, bnx, bny))
                        {
                            b.Xmm = bnx;
                            b.Ymm = bny;
                            b.HeightLevel = Terrain.GetHeightAtMm(b.Xmm, b.Ymm);
                        }
                    }
                }
            }
        }

        #endregion

        #region 상태 해시 & 스냅샷

        public uint ComputeStateHash()
        {
            uint hash = unchecked((uint)_nextUnitId * SimulationConst.HashPrime1);
            hash ^= unchecked((uint)_winnerPlayerId * SimulationConst.HashPrime2);
            hash ^= unchecked((uint)_trainSpawnCursor * SimulationConst.HashPrime3);
            for (int p = 1; p <= 4; p++)
                hash ^= unchecked((uint)GetResource(p) * (p % 2 == 0 ? SimulationConst.HashPrime1 : SimulationConst.HashPrime3));

            for (int i = 0; i < _resourceNodes.Count; i++)
            {
                var rn = _resourceNodes[i];
                hash ^= unchecked((uint)(rn.Id * 37 + rn.Remaining) * SimulationConst.HashPrime2);
            }

            for (int i = 0; i < _units.Count; i++)
            {
                var u = _units[i];
                hash ^= unchecked((uint)u.Id * SimulationConst.HashPrime1);
                hash ^= unchecked((uint)u.OwnerId * SimulationConst.HashPrime2);
                hash ^= unchecked((uint)u.Xmm * SimulationConst.HashPrime3);
                hash ^= unchecked((uint)u.Ymm * SimulationConst.HashPrime1);
                hash ^= unchecked((uint)u.Hp * SimulationConst.HashPrime2);
                hash ^= unchecked((uint)u.CooldownLeft * SimulationConst.HashPrime3);
                hash ^= unchecked((uint)u.FacingDeg * SimulationConst.HashPrime2);
                hash ^= unchecked((uint)(u.CarryAmount * 53 + u.BuildProgress * 19 + (u.IsUnderConstruction ? 1 : 0)) * SimulationConst.HashPrime3);
                hash ^= unchecked((uint)((int)u.Order * 31 + (u.InShallowWater ? 1 : 0) + u.HeightLevel * 7) * SimulationConst.HashPrime1);
                hash = (hash << 5) | (hash >> 27);
            }
            return hash;
        }

        public string DescribeState()
        {
            return $"winnerTeam={_winnerPlayerId} res=[P1:{GetResource(1)},P2:{GetResource(2)},P3:{GetResource(3)},P4:{GetResource(4)}] units={_units.Count}";
        }

        public void WriteSnapshot(SnapshotWriter w)
        {
            w.Int(nameof(ActivePlayerCount), ActivePlayerCount);
            w.Int(nameof(_nextUnitId), _nextUnitId);
            w.Int(nameof(_nextResourceId), _nextResourceId);
            w.Int(nameof(_trainSpawnCursor), _trainSpawnCursor);
            w.Int(nameof(_winnerPlayerId), _winnerPlayerId);
            w.DictIntInt(nameof(_resources), _resources);

            w.Int("NodeCount", _resourceNodes.Count);
            for (int i = 0; i < _resourceNodes.Count; i++)
            {
                var rn = _resourceNodes[i];
                w.Int("NId", rn.Id);
                w.Int("NX", rn.Xmm);
                w.Int("NY", rn.Ymm);
                w.Int("NRem", rn.Remaining);
                w.Int("NMax", rn.MaxAmount);
                w.Bool("NRich", rn.IsRich);
            }

            w.Int("UnitCount", _units.Count);
            for (int i = 0; i < _units.Count; i++)
            {
                var u = _units[i];
                w.Int("Id", u.Id);
                w.Int("Owner", u.OwnerId);
                w.Int("Kind", (int)u.Kind);
                w.Int("X", u.Xmm);
                w.Int("Y", u.Ymm);
                w.Int("Hp", u.Hp);
                w.Int("Cd", u.CooldownLeft);
                w.Int("Facing", u.FacingDeg);
                w.Int("Order", (int)u.Order);
                w.Int("TX", u.TargetXmm);
                w.Int("TY", u.TargetYmm);
                w.Int("Tgt", u.TargetUnitId);
                w.Int("Carry", u.CarryAmount);
                w.Int("TgtRes", u.TargetResourceId);
                w.Int("GatherT", u.GatherWorkTicks);
                w.Bool("UnderBuild", u.IsUnderConstruction);
                w.Int("BuildProg", u.BuildProgress);
                w.Int("BuildTot", u.BuildTotalTicks);
                w.Bool("Shallow", u.InShallowWater);
                w.Int("Height", u.HeightLevel);
                w.ListVec2I("Path", u.Path);
                w.Int("PathIdx", u.PathIndex);
                w.Int("Repath", u.NextRepathTick);
                w.Int("Stuck", u.StuckTicks);
                w.Int("ProgX", u.ProgressAnchorXmm);
                w.Int("ProgY", u.ProgressAnchorYmm);
                w.Int("ProgT", u.ProgressTicks);
            }
        }

        public void ReadSnapshot(SnapshotReader r)
        {
            ActivePlayerCount = r.Int();
            _nextUnitId = r.Int();
            _nextResourceId = r.Int();
            _trainSpawnCursor = r.Int();
            _winnerPlayerId = r.Int();
            r.DictIntIntInto(_resources);

            int nodeCount = r.Int();
            _resourceNodes.Clear();
            for (int i = 0; i < nodeCount; i++)
            {
                _resourceNodes.Add(new ResourceNode
                {
                    Id = r.Int(),
                    Xmm = r.Int(),
                    Ymm = r.Int(),
                    Remaining = r.Int(),
                    MaxAmount = r.Int(),
                    IsRich = r.Bool(),
                });
            }

            int count = r.Int();
            _units.Clear();
            Terrain.ClearBuildingBlocks();
            for (int i = 0; i < count; i++)
            {
                int id = r.Int();
                int owner = r.Int();
                var kind = (UnitKind)r.Int();
                int x = r.Int();
                int y = r.Int();
                var u = SpawnUnit(owner, kind, x, y, underConstruction: false, ejectOverlapping: false);
                u.Id = id;
                u.Hp = r.Int();
                if (u.Hp <= 0 && IsBuilding(u.Kind))
                    Terrain.SetBuildingBlocked(u.Xmm, u.Ymm, u.RadiusMm, false);
                u.CooldownLeft = r.Int();
                u.FacingDeg = r.Int();
                u.PrevFacingDeg = u.FacingDeg;
                u.Order = (UnitOrder)r.Int();
                u.TargetXmm = r.Int();
                u.TargetYmm = r.Int();
                u.TargetUnitId = r.Int();
                u.CarryAmount = r.Int();
                u.TargetResourceId = r.Int();
                u.GatherWorkTicks = r.Int();
                u.IsUnderConstruction = r.Bool();
                u.BuildProgress = r.Int();
                u.BuildTotalTicks = r.Int();
                u.InShallowWater = r.Bool();
                u.HeightLevel = r.Int();
                r.ListVec2IInto(u.Path);
                u.PathIndex = r.Int();
                u.NextRepathTick = r.Int();
                u.StuckTicks = r.Int();
                u.ProgressAnchorXmm = r.Int();
                u.ProgressAnchorYmm = r.Int();
                u.ProgressTicks = r.Int();
            }
            _recentEffects.Clear();
            _recentWorkEffects.Clear();
        }

        #endregion

        private static void TurnTowards(UnitState u, long dx, long dy)
        {
            if (u.TurnRateDegPerTick <= 0 || (dx == 0 && dy == 0)) return;
            int desired = IntAtan2Deg(dx, dy);
            int diff = ((desired - u.FacingDeg + 540) % 360) - 180;
            int step = Clamp(diff, -u.TurnRateDegPerTick, u.TurnRateDegPerTick);
            u.FacingDeg = (u.FacingDeg + step + 360) % 360;
        }

        // 0..16 구간 atan(k/16) * 180 / pi * 10 (0.1도 단위 정수 테이블 — 100% 플랫폼 독립 결정론)
        private static readonly int[] AtanLutDeciDeg =
        {
            0, 36, 71, 106, 140, 174, 206, 236, 266, 294, 320, 345, 369, 391, 412, 432, 450
        };

        /// <summary>100% 정수 결정론적 atan2(dx, dz) → 0..359도 (0=+Z, 90=+X, 180=-Z, 270=-X).</summary>
        private static int IntAtan2Deg(long dx, long dz)
        {
            if (dx == 0 && dz == 0) return 0;
            long ax = dx < 0 ? -dx : dx;
            long az = dz < 0 ? -dz : dz;

            int octantDeg;
            if (ax <= az)
            {
                octantDeg = AtanRatioDeg(ax, az);
            }
            else
            {
                octantDeg = 90 - AtanRatioDeg(az, ax);
            }

            int deg;
            if (dx >= 0 && dz >= 0) deg = octantDeg;
            else if (dx >= 0 && dz < 0) deg = 180 - octantDeg;
            else if (dx < 0 && dz < 0) deg = 180 + octantDeg;
            else deg = 360 - octantDeg;

            deg %= 360;
            return deg < 0 ? deg + 360 : deg;
        }

        private static int AtanRatioDeg(long num, long den)
        {
            if (den <= 0 || num <= 0) return 0;
            if (num >= den) return 45;
            long scaled = num * 16;
            int idx = (int)(scaled / den);
            if (idx >= 16) return 45;
            long rem = scaled - idx * den;
            int a = AtanLutDeciDeg[idx];
            int b = AtanLutDeciDeg[idx + 1];
            int deci = a + (int)((b - a) * rem / den);
            return (deci + 5) / 10;
        }

        private static int Clamp(int v, int min, int max) => v < min ? min : (v > max ? max : v);

        private static int IntSqrt(long n)
        {
            if (n <= 0) return 0;
            long x = n;
            long y = (x + 1) >> 1;
            while (y < x) { x = y; y = (x + n / x) >> 1; }
            return (int)x;
        }
    }

    public sealed class PlaytestMoveHandler : CommandHandlerBase<MoveCommand>
    {
        private readonly PlaytestRtsSystem _sys;
        public override CommandType TargetType => CommandType.Move;
        public PlaytestMoveHandler(PlaytestRtsSystem sys) => _sys = sys;
        protected override void ExecuteTyped(MoveCommand c, int tick) => _sys.IssueMove(c.PlayerId, c.UnitIds, c.TargetX, c.TargetZ, attackMove: false);
    }

    public sealed class PlaytestAttackMoveHandler : CommandHandlerBase<AttackMoveCommand>
    {
        private readonly PlaytestRtsSystem _sys;
        public override CommandType TargetType => CommandType.AttackMove;
        public PlaytestAttackMoveHandler(PlaytestRtsSystem sys) => _sys = sys;
        protected override void ExecuteTyped(AttackMoveCommand c, int tick) => _sys.IssueMove(c.PlayerId, c.UnitIds, c.TargetX, c.TargetZ, attackMove: true);
    }

    public sealed class PlaytestAttackHandler : CommandHandlerBase<AttackCommand>
    {
        private readonly PlaytestRtsSystem _sys;
        public override CommandType TargetType => CommandType.Attack;
        public PlaytestAttackHandler(PlaytestRtsSystem sys) => _sys = sys;
        protected override void ExecuteTyped(AttackCommand c, int tick) => _sys.IssueAttack(c.PlayerId, c.UnitIds, c.TargetEntityId);
    }

    public sealed class PlaytestStopHandler : CommandHandlerBase<StopCommand>
    {
        private readonly PlaytestRtsSystem _sys;
        public override CommandType TargetType => CommandType.Stop;
        public PlaytestStopHandler(PlaytestRtsSystem sys) => _sys = sys;
        protected override void ExecuteTyped(StopCommand c, int tick) => _sys.IssueStop(c.PlayerId, c.UnitIds);
    }

    public sealed class PlaytestTrainHandler : CommandHandlerBase<TrainCommand>
    {
        private readonly PlaytestRtsSystem _sys;
        public override CommandType TargetType => CommandType.Train;
        public PlaytestTrainHandler(PlaytestRtsSystem sys) => _sys = sys;
        protected override void ExecuteTyped(TrainCommand c, int tick) => _sys.IssueTrain(c.PlayerId, c.UnitTypeId);
    }

    public sealed class PlaytestGatherHandler : CommandHandlerBase<GatherCommand>
    {
        private readonly PlaytestRtsSystem _sys;
        public override CommandType TargetType => CommandType.Gather;
        public PlaytestGatherHandler(PlaytestRtsSystem sys) => _sys = sys;
        protected override void ExecuteTyped(GatherCommand c, int tick) => _sys.IssueGather(c.PlayerId, c.UnitIds, c.ResourceNodeId);
    }

    public sealed class PlaytestBuildHandler : CommandHandlerBase<BuildCommand>
    {
        private readonly PlaytestRtsSystem _sys;
        public override CommandType TargetType => CommandType.Build;
        public PlaytestBuildHandler(PlaytestRtsSystem sys) => _sys = sys;
        protected override void ExecuteTyped(BuildCommand c, int tick) => _sys.IssueBuild(c.PlayerId, c.UnitIds, c.BuildingTypeId, c.GridX, c.GridY);
    }

    public sealed class PlaytestCustomHandler : CommandHandlerBase<CustomCommand>
    {
        private readonly PlaytestRtsSystem _sys;
        public override CommandType TargetType => CommandType.Custom;
        public PlaytestCustomHandler(PlaytestRtsSystem sys) => _sys = sys;
        protected override void ExecuteTyped(CustomCommand c, int tick)
        {
            if (c.SubType == 1) _sys.IssueHealAbility(c.PlayerId, c.UnitIds);
            else if (c.SubType == 2 && c.Payload != null && c.Payload.Length >= 4)
            {
                int bldgId = BitConverter.ToInt32(c.Payload, 0);
                _sys.IssueConstructAssist(c.PlayerId, c.UnitIds, bldgId);
            }
        }
    }
}
