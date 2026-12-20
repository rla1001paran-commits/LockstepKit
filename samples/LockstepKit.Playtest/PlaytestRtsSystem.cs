using System;
using System.Collections.Generic;
using LockstepKit.Core;
using LockstepKit.Core.Snapshot;
using LockstepKit.Simulation;
using LockstepKit.Simulation.Commands;
using LockstepKit.Simulation.Deterministic;

namespace LockstepKit.Playtest
{
    public enum ResourceType : byte
    {
        TypeA = 0, // 생체 비중 높음 (미네랄 / 바이오 크리스탈)
        TypeB = 1, // 기계 비중 높음 (에너지 코어 / 가스)
    }

    public enum UnitKind
    {
        Base = 0,
        Infantry = 1,
        Ranger = 2,
        Heavy = 3,
        Worker = 4,
        Barracks = 5,
        Turret = 6,
        Range = 7,    // 생체 원거리(Ranger) 전용 생산 건물 (사격장)
        Factory = 8,  // 기계 전차(Heavy) 전용 생산 건물 (군수공장)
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
        HoldPosition = 7,
        Patrol = 8,
    }

    public enum AutoGatherPolicy : byte
    {
        Auto = 0,
        FocusA = 1,
        Balanced = 2,
        FocusB = 3,
    }

    public enum UnitStance : byte
    {
        Aggressive = 0,
        Defensive = 1,
        Passive = 2,
    }

    public enum ResearchKind : byte
    {
        Weapon = 0,          // 전투 화력 (+15%/Lv)
        Armor = 1,           // 장갑 방어 (-12% 피해/Lv)
        GatherSpeed = 2,     // 채집 속도 (+18%/Lv)
        ProductionSpeed = 3, // 생산 속도 (+18%/Lv)
    }

    /// <summary>
    /// 256x256 1:1:1:1(4인 FFA) 및 1:1(2인) 지원 결정론적 RTS 시뮬레이션 시스템 (<see cref="ISimSystem"/>).
    /// - 이중 자원(A 생체 비중 / B 기계 비중), 1자원 1유닛 독점 점유, 빈 자원 없을 시 최단 완료 자원 대기
    /// - 순수 채집 경제 (자동/처치 수입 없음), 본진 1개 + 일꾼 1기 시작, 본진 멀티 확장 가능
    /// - 모든 전투/일꾼 유닛별 전용 생산 건물: Base→Worker, Barracks→Infantry, Range→Ranger, Factory→Heavy
    /// </summary>
    public sealed class PlaytestRtsSystem : ISimSystem
    {
        public const int MapWidthMm = TerrainMap.Width * TerrainMap.TileSizeMm;
        public const int MapHeightMm = TerrainMap.Height * TerrainMap.TileSizeMm;
        public const int StartResourceA = 50;
        public const int StartResourceB = 0;
        public const int HealCostA = 40;
        public const int HealCostB = 0;
        public const int HealAmount = 35;
        public const int GatherDurationTypeATicks = 40; // A타입(생체/미네랄) 기본 채집시간: 2.0초 (20Hz)
        public const int GatherDurationTypeBTicks = 48; // B타입(기계/에너지코어) 기본 채집시간: 2.4초 (20Hz)
        public const int GatherDurationTicks = GatherDurationTypeATicks;
        public const int MaxTrainQueue = 5;             // 생산 건물당 최대 대기열
        public const int MaxUnitsPerPlayer = 64;
        public const int MaxWorkersPerPlayer = 24;

        /// <summary>일꾼 채집 속도 배율(%, 100=기본, 200=2배 빠름). 100% 정수 결정론.</summary>
        public int GatherSpeedPercent { get; set; } = 100;
        /// <summary>유닛 생산 속도 배율(%, 100=기본, 200=2배 빠름). 100% 정수 결정론.</summary>
        public int ProductionSpeedPercent { get; set; } = 100;

        public readonly struct ExpansionSite
        {
            public readonly int Xmm;
            public readonly int Ymm;
            public readonly bool IsMain;
            public readonly bool IsRich;

            public ExpansionSite(int xMm, int yMm, bool isMain, bool isRich)
            {
                Xmm = xMm;
                Ymm = yMm;
                IsMain = isMain;
                IsRich = isRich;
            }
        }

        public sealed class ResourceNode
        {
            public int Id;
            public int Xmm;
            public int Ymm;
            public int Remaining;
            public int MaxAmount;
            public bool IsRich;
            public ResourceType Type;
            public int OccupiedByUnitId = -1;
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
            public int PatrolAnchorXmm;
            public int PatrolAnchorYmm;
            public int TargetUnitId;
            public UnitStance Stance;
            public bool AutoProductionDisabled;

            // 경제·건설·생산 큐 상태 (결정론)
            public int CarryAmount;
            public ResourceType CarryType;
            public ResourceType DesiredResourceType;
            public int TargetResourceId;
            public int GatherWorkTicks;
            public int GatherTotalTicks;
            public bool IsWaitingForResource;
            public bool IsUnderConstruction;
            public int BuildProgress;
            public int BuildTotalTicks;
            public List<UnitKind> TrainQueue = new List<UnitKind>(MaxTrainQueue);
            public int TrainProgress;
            public int TrainTotalTicks;

            // 지형·고도·길찾기(하이브리드 FlowField + A*) 상태 (결정론)
            public bool InShallowWater;
            public int HeightLevel; // 0=물, 1=평지/경사로, 2=고지대
            public bool UseFlowField;
            public int FlowGoalX;
            public int FlowGoalY;
            public sbyte FormationLane; // 행군 시 좌/우 추월·대형 선호 레인 (-2..+2)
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
            public ResourceType ResourceType;
            public int SpawnTick;
        }

        public string Name => "PlaytestRtsSystem";
        public int Order => 10;

        public TerrainMap Terrain { get; } = new TerrainMap();
        public FlowFieldCache FlowFields { get; }

        /// <summary>활성 플레이어 수 (2 = 1v1, 4 = 1:1:1:1 FFA). 게임 시작 시 명부 길이에 맞춰 설정됩니다.</summary>
        public int ActivePlayerCount { get; set; } = 4;

        public sealed class PlayerAutoState
        {
            public bool AutoOpsEnabled;
            public AutoGatherPolicy GatherPolicy;
            public bool SaveMode;
            public bool AutoWorker = true;
            public bool AutoJoin = true;
            public int InfantryWeight = 2;
            public int RangerWeight = 1;
            public int HeavyWeight = 1;
            public bool HasRally;
            public int RallyXmm;
            public int RallyYmm;
            public int WeaponLv;
            public int ArmorLv;
            public int GatherLv;
            public int ProdLv;
            public int ActiveResearchKind = -1;
            public int ResearchProgress;
            public int ResearchTotalTicks;
            public List<int> ResearchQueue = new List<int>(4);

            public void Reset()
            {
                AutoOpsEnabled = false;
                GatherPolicy = AutoGatherPolicy.Auto;
                SaveMode = false;
                AutoWorker = true;
                AutoJoin = true;
                InfantryWeight = 2;
                RangerWeight = 1;
                HeavyWeight = 1;
                HasRally = false;
                RallyXmm = 0;
                RallyYmm = 0;
                WeaponLv = 0;
                ArmorLv = 0;
                GatherLv = 0;
                ProdLv = 0;
                ActiveResearchKind = -1;
                ResearchProgress = 0;
                ResearchTotalTicks = 0;
                ResearchQueue.Clear();
            }

            public int GetResearchLevel(ResearchKind kind)
            {
                switch (kind)
                {
                    case ResearchKind.Weapon: return WeaponLv;
                    case ResearchKind.Armor: return ArmorLv;
                    case ResearchKind.GatherSpeed: return GatherLv;
                    case ResearchKind.ProductionSpeed: return ProdLv;
                    default: return 0;
                }
            }

            public void IncrementResearchLevel(ResearchKind kind)
            {
                switch (kind)
                {
                    case ResearchKind.Weapon: if (WeaponLv < 3) WeaponLv++; break;
                    case ResearchKind.Armor: if (ArmorLv < 3) ArmorLv++; break;
                    case ResearchKind.GatherSpeed: if (GatherLv < 3) GatherLv++; break;
                    case ResearchKind.ProductionSpeed: if (ProdLv < 3) ProdLv++; break;
                }
            }
        }

        private readonly DeterministicRandom _rng;
        private readonly List<UnitState> _units = new List<UnitState>(256);
        private readonly List<ResourceNode> _resourceNodes = new List<ResourceNode>(128);
        private readonly List<ExpansionSite> _expansionSites = new List<ExpansionSite>(16);
        private readonly Dictionary<int, int> _resourceA = new Dictionary<int, int>();
        private readonly Dictionary<int, int> _resourceB = new Dictionary<int, int>();
        private readonly PlayerAutoState[] _playerAuto = { new PlayerAutoState(), new PlayerAutoState(), new PlayerAutoState(), new PlayerAutoState(), new PlayerAutoState() };
        private readonly List<AttackEffect> _recentEffects = new List<AttackEffect>(64); // 표시 전용
        private readonly List<WorkEffect> _recentWorkEffects = new List<WorkEffect>(64); // 표시 전용
        private int _nextUnitId = 1;
        private int _nextResourceId = 1;
        private int _trainSpawnCursor;
        private int _winnerPlayerId; // 0=진행중, 1~4=최후 생존 플레이어 승, -1=무승부

        public IReadOnlyList<UnitState> Units => _units;
        public IReadOnlyList<ResourceNode> ResourceNodes => _resourceNodes;
        public IReadOnlyList<ExpansionSite> ExpansionSites => _expansionSites;
        public IReadOnlyList<AttackEffect> RecentEffects => _recentEffects;
        public IReadOnlyList<WorkEffect> RecentWorkEffects => _recentWorkEffects;
        /// <summary>0=진행 중, 1~4=해당 플레이어 승리(1:1:1:1 FFA / 1:1), -1=무승부.</summary>
        public int WinnerPlayerId => _winnerPlayerId;

        public PlaytestRtsSystem(DeterministicRandom rng)
        {
            _rng = rng;
            FlowFields = new FlowFieldCache(Terrain);
        }

        public static bool IsBuilding(UnitKind kind)
            => kind == UnitKind.Base || kind == UnitKind.Barracks || kind == UnitKind.Turret
            || kind == UnitKind.Range || kind == UnitKind.Factory;

        public static bool IsCombatUnit(UnitKind kind)
            => kind == UnitKind.Infantry || kind == UnitKind.Ranger || kind == UnitKind.Heavy;

        public static UnitKind GetProducerBuilding(UnitKind unitKind)
        {
            switch (unitKind)
            {
                case UnitKind.Worker: return UnitKind.Base;
                case UnitKind.Infantry: return UnitKind.Barracks;
                case UnitKind.Ranger: return UnitKind.Range;
                case UnitKind.Heavy: return UnitKind.Factory;
                default: return UnitKind.Base;
            }
        }

        public static int GetTeamId(int playerId) => playerId;
        public static bool IsEnemy(int pA, int pB) => pA != pB;

        public int GetResourceA(int playerId) => _resourceA.TryGetValue(playerId, out int v) ? v : 0;
        public int GetResourceB(int playerId) => _resourceB.TryGetValue(playerId, out int v) ? v : 0;
        public int GetResource(int playerId) => GetResourceA(playerId);

        public bool CanAfford(int playerId, int costA, int costB)
            => GetResourceA(playerId) >= costA && GetResourceB(playerId) >= costB;

        public bool CanAfford(int playerId, UnitKind kind)
        {
            GetUnitCost(kind, out int costA, out int costB);
            return CanAfford(playerId, costA, costB);
        }

        private void SpendResources(int playerId, int costA, int costB)
        {
            _resourceA[playerId] = GetResourceA(playerId) - costA;
            _resourceB[playerId] = GetResourceB(playerId) - costB;
        }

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

        public int CountQueuedUnits(int playerId, UnitKind? filterKind = null)
        {
            int c = 0;
            for (int i = 0; i < _units.Count; i++)
            {
                var u = _units[i];
                if (u.Hp <= 0 || u.OwnerId != playerId || u.IsUnderConstruction || u.TrainQueue.Count == 0) continue;
                if (!filterKind.HasValue)
                {
                    c += u.TrainQueue.Count;
                }
                else
                {
                    for (int q = 0; q < u.TrainQueue.Count; q++)
                        if (u.TrainQueue[q] == filterKind.Value) c++;
                }
            }
            return c;
        }

        public int CountUnitsIncludingQueued(int playerId) => CountUnits(playerId) + CountQueuedUnits(playerId);

        public int CountUnitsOfKindIncludingQueued(int playerId, UnitKind kind)
            => CountUnitsOfKind(playerId, kind) + CountQueuedUnits(playerId, kind);

        /// <summary>지정 생산 건물 중 현재 생산 큐에 여유가 있는(대기열 &lt; maxQueue) 완공 건물이 있는지 확인합니다.</summary>
        public bool HasProducerWithCapacity(int playerId, UnitKind producerKind, int maxQueue = MaxTrainQueue)
        {
            for (int i = 0; i < _units.Count; i++)
            {
                var u = _units[i];
                if (u.OwnerId == playerId && u.Hp > 0 && u.Kind == producerKind && !u.IsUnderConstruction && u.TrainQueue.Count < maxQueue)
                    return true;
            }
            return false;
        }

        public PlayerAutoState GetPlayerAuto(int playerId)
            => (playerId >= 1 && playerId <= 4) ? _playerAuto[playerId] : _playerAuto[0];

        public static void GetResearchInfo(ResearchKind kind, int nextLv, out int costA, out int costB, out int durationTicks)
        {
            int scale = Math.Max(1, nextLv);
            switch (kind)
            {
                case ResearchKind.Weapon:          costA = 80 + scale * 30;  costB = 20 + scale * 15; durationTicks = 160; break;
                case ResearchKind.Armor:           costA = 70 + scale * 25;  costB = 35 + scale * 20; durationTicks = 160; break;
                case ResearchKind.GatherSpeed:     costA = 90 + scale * 30;  costB = 0;               durationTicks = 140; break;
                case ResearchKind.ProductionSpeed: costA = 85 + scale * 25;  costB = 25 + scale * 15; durationTicks = 150; break;
                default:                           costA = 100;              costB = 0;               durationTicks = 150; break;
            }
        }

        public int GetGatherDurationTicks(ResourceType type, int ownerId = 0)
        {
            int baseTicks = type == ResourceType.TypeB ? GatherDurationTypeBTicks : GatherDurationTypeATicks;
            int bonus = (ownerId >= 1 && ownerId <= 4) ? _playerAuto[ownerId].GatherLv * 18 : 0;
            int pct = GatherSpeedPercent + bonus;
            if (pct < 10) pct = 10;
            return Math.Max(5, baseTicks * 100 / pct);
        }

        public static int GetBaseUnitTrainTicks(UnitKind kind)
        {
            switch (kind)
            {
                case UnitKind.Worker:   return 60;  // 3.0초
                case UnitKind.Infantry: return 50;  // 2.5초
                case UnitKind.Ranger:   return 65;  // 3.25초
                case UnitKind.Heavy:    return 100; // 5.0초 (대형 기계 전차)
                default:                return 50;
            }
        }

        public int GetUnitTrainTicks(UnitKind kind, int ownerId = 0)
        {
            int baseTicks = GetBaseUnitTrainTicks(kind);
            int bonus = (ownerId >= 1 && ownerId <= 4) ? _playerAuto[ownerId].ProdLv * 18 : 0;
            int pct = ProductionSpeedPercent + bonus;
            if (pct < 10) pct = 10;
            return Math.Max(5, baseTicks * 100 / pct);
        }

        public int CountWorkersByResourceType(int playerId, ResourceType type)
        {
            int c = 0;
            for (int i = 0; i < _units.Count; i++)
            {
                var u = _units[i];
                if (u.Hp <= 0 || u.OwnerId != playerId || u.Kind != UnitKind.Worker) continue;
                if (u.Order == UnitOrder.Gather)
                {
                    var node = FindResourceNode(u.TargetResourceId);
                    var rt = node != null ? node.Type : u.DesiredResourceType;
                    if (rt == type) c++;
                }
                else if (u.Order == UnitOrder.ReturnResource && u.CarryType == type)
                {
                    c++;
                }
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

        /// <summary>
        /// 자원 비용: A타입(생체/기본 인프라 비중 높음), B타입(기계/하이테크 비중 높음).
        /// </summary>
        public static void GetUnitCost(UnitKind kind, out int costA, out int costB)
        {
            switch (kind)
            {
                case UnitKind.Worker:   costA = 40;  costB = 0;   break; // 본진 생산
                case UnitKind.Infantry: costA = 50;  costB = 0;   break; // 생체 보병 (A 100%)
                case UnitKind.Ranger:   costA = 65;  costB = 20;  break; // 생체 원거리 (A 높음, B 소량)
                case UnitKind.Heavy:    costA = 50;  costB = 100; break; // 기계 중전차 (B 비중 높음!)
                case UnitKind.Base:     costA = 280; costB = 0;   break; // 멀티 확장 본진
                case UnitKind.Barracks: costA = 100; costB = 0;   break; // 보병 생산 건물
                case UnitKind.Range:    costA = 110; costB = 20;  break; // 원거리 생산 건물
                case UnitKind.Factory:  costA = 110; costB = 60;  break; // 기계 생산 건물
                case UnitKind.Turret:   costA = 70;  costB = 30;  break; // 방어 포탑
                default:                costA = 0;   costB = 0;   break;
            }
        }

        public static int GetUnitCost(UnitKind kind)
        {
            GetUnitCost(kind, out int a, out _);
            return a;
        }

        public static int GetBuildingBuildTicks(UnitKind kind)
        {
            switch (kind)
            {
                case UnitKind.Base: return 95;
                case UnitKind.Barracks: return 55;
                case UnitKind.Range: return 60;
                case UnitKind.Factory: return 70;
                case UnitKind.Turret: return 45;
                default: return 50;
            }
        }

        public static int GetUnitRadiusMm(UnitKind kind)
        {
            switch (kind)
            {
                case UnitKind.Base: return 2_400;
                case UnitKind.Barracks: return 2_050;
                case UnitKind.Range: return 2_000;
                case UnitKind.Factory: return 2_200;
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
            Terrain.ResetDiagnostics();
            FlowFields.Clear(resetStats: true);
            _units.Clear();
            _resourceNodes.Clear();
            _expansionSites.Clear();
            _resourceA.Clear();
            _resourceB.Clear();
            for (int p = 0; p < _playerAuto.Length; p++)
                _playerAuto[p].Reset();
            _recentEffects.Clear();
            _recentWorkEffects.Clear();
            _nextUnitId = 1;
            _nextResourceId = 1;
            _trainSpawnCursor = 0;
            _winnerPlayerId = 0;

            SpawnMapResourceNodes();

            int players = ActivePlayerCount >= 4 ? 4 : 2;
            for (int p = 1; p <= players; p++)
            {
                _resourceA[p] = StartResourceA;
                _resourceB[p] = StartResourceB;
            }

            if (players == 2)
            {
                SpawnStartingForce(1, 24_000, 24_000, dirX: 1, dirY: 1);
                SpawnStartingForce(2, MapWidthMm - 24_000, MapHeightMm - 24_000, dirX: -1, dirY: -1);
            }
            else
            {
                // 256x256 4코너 1:1:1:1 FFA 배치
                SpawnStartingForce(1, 24_000, 24_000, dirX: 1, dirY: 1);
                SpawnStartingForce(2, MapWidthMm - 24_000, 24_000, dirX: -1, dirY: 1);
                SpawnStartingForce(3, 24_000, MapHeightMm - 24_000, dirX: 1, dirY: -1);
                SpawnStartingForce(4, MapWidthMm - 24_000, MapHeightMm - 24_000, dirX: -1, dirY: -1);
            }
        }

        private void SpawnMapResourceNodes()
        {
            // ── 1) 4개 모서리 본진 (각 6 A × 2,500 + 3 B × 2,500 = 22,500 자원) ──
            AddMainBaseCluster(24_000, 24_000, mirrorX: false, mirrorY: false);
            AddMainBaseCluster(MapWidthMm - 24_000, 24_000, mirrorX: true, mirrorY: false);
            AddMainBaseCluster(24_000, MapHeightMm - 24_000, mirrorX: false, mirrorY: true);
            AddMainBaseCluster(MapWidthMm - 24_000, MapHeightMm - 24_000, mirrorX: true, mirrorY: true);

            // ── 2) 4개 앞마당 멀티 평지 (각 5 A × 2,500 + 3 B × 2,500 = 20,000 자원) ──
            AddNaturalCluster(76_000, 30_000, mirrorX: false, mirrorY: false);
            AddNaturalCluster(MapWidthMm - 76_000, 30_000, mirrorX: true, mirrorY: false);
            AddNaturalCluster(76_000, MapHeightMm - 30_000, mirrorX: false, mirrorY: true);
            AddNaturalCluster(MapWidthMm - 76_000, MapHeightMm - 30_000, mirrorX: true, mirrorY: true);

            // ── 3) 4개 외곽 방면(북·남·서·동) 전략 멀티 고지대 (각 4 Rich A × 3,000 + 3 Rich B × 3,000) ──
            AddHorizontalMidCluster(128_000, 26_000, isSouth: false);
            AddHorizontalMidCluster(128_000, MapHeightMm - 26_000, isSouth: true);
            AddVerticalMidCluster(26_000, 128_000, isEast: false);
            AddVerticalMidCluster(MapWidthMm - 26_000, 128_000, isEast: true);

            // ── 4) 정중앙 "왕좌의 고지" (6 Rich A × 3,500 + 4 Rich B × 3,500 = 35,000 자원!) ──
            _expansionSites.Add(new ExpansionSite(128_000, 128_000, isMain: false, isRich: true));
            AddResourceNode(117_000, 124_000, 3500, isRich: true, ResourceType.TypeA);
            AddResourceNode(117_000, 132_000, 3500, isRich: true, ResourceType.TypeA);
            AddResourceNode(139_000, 124_000, 3500, isRich: true, ResourceType.TypeA);
            AddResourceNode(139_000, 132_000, 3500, isRich: true, ResourceType.TypeA);
            AddResourceNode(128_000, 116_000, 3500, isRich: true, ResourceType.TypeA);
            AddResourceNode(128_000, 140_000, 3500, isRich: true, ResourceType.TypeA);

            AddResourceNode(121_500, 118_500, 3500, isRich: true, ResourceType.TypeB);
            AddResourceNode(134_500, 118_500, 3500, isRich: true, ResourceType.TypeB);
            AddResourceNode(121_500, 137_500, 3500, isRich: true, ResourceType.TypeB);
            AddResourceNode(134_500, 137_500, 3500, isRich: true, ResourceType.TypeB);
        }

        private void AddMainBaseCluster(int baseX, int baseY, bool mirrorX, bool mirrorY)
        {
            _expansionSites.Add(new ExpansionSite(baseX, baseY, isMain: true, isRich: false));
            int sx = mirrorX ? -1 : 1;
            int sy = mirrorY ? -1 : 1;

            // 6 Type-A (생체/미네랄) 호형 배치
            int[,] aOffsets = { { -12_500, -1_000 }, { -12_500, -5_500 }, { -10_500, -10_000 }, { -5_500, -12_500 }, { -1_000, -12_500 }, { 3_500, -12_500 } };
            for (int i = 0; i < aOffsets.GetLength(0); i++)
                AddResourceNode(baseX + sx * aOffsets[i, 0], baseY + sy * aOffsets[i, 1], 2500, false, ResourceType.TypeA);

            // 3 Type-B (기계/에너지 코어) 양측면 배치
            int[,] bOffsets = { { -12_500, 4_500 }, { -12_500, 9_500 }, { 8_500, -12_500 } };
            for (int i = 0; i < bOffsets.GetLength(0); i++)
                AddResourceNode(baseX + sx * bOffsets[i, 0], baseY + sy * bOffsets[i, 1], 2500, false, ResourceType.TypeB);
        }

        private void AddNaturalCluster(int siteX, int siteY, bool mirrorX, bool mirrorY)
        {
            _expansionSites.Add(new ExpansionSite(siteX, siteY, isMain: false, isRich: false));
            int sx = mirrorX ? -1 : 1;
            int sy = mirrorY ? -1 : 1;

            // 5 Type-A 외곽 호형
            int[,] aOffsets = { { -9_500, -10_500 }, { -5_000, -12_500 }, { 0, -13_000 }, { 5_000, -12_500 }, { 9_500, -10_500 } };
            for (int i = 0; i < aOffsets.GetLength(0); i++)
                AddResourceNode(siteX + sx * aOffsets[i, 0], siteY + sy * aOffsets[i, 1], 2500, false, ResourceType.TypeA);

            // 3 Type-B 측면
            int[,] bOffsets = { { -11_500, -5_000 }, { 11_500, -5_000 }, { -11_500, 1_000 } };
            for (int i = 0; i < bOffsets.GetLength(0); i++)
                AddResourceNode(siteX + sx * bOffsets[i, 0], siteY + sy * bOffsets[i, 1], 2500, false, ResourceType.TypeB);
        }

        private void AddHorizontalMidCluster(int siteX, int siteY, bool isSouth)
        {
            _expansionSites.Add(new ExpansionSite(siteX, siteY, isMain: false, isRich: true));
            int sy = isSouth ? -1 : 1;

            // 북/남 멀티 고지대 [114..141, 11..38] 내부 외곽선
            int[,] aOffsets = { { -7_500, -10_000 }, { -2_500, -11_000 }, { 2_500, -11_000 }, { 7_500, -10_000 } };
            for (int i = 0; i < aOffsets.GetLength(0); i++)
                AddResourceNode(siteX + aOffsets[i, 0], siteY + sy * aOffsets[i, 1], 3000, true, ResourceType.TypeA);

            int[,] bOffsets = { { -10_500, -5_000 }, { 10_500, -5_000 }, { -10_500, 6_500 } };
            for (int i = 0; i < bOffsets.GetLength(0); i++)
                AddResourceNode(siteX + bOffsets[i, 0], siteY + sy * bOffsets[i, 1], 3000, true, ResourceType.TypeB);
        }

        private void AddVerticalMidCluster(int siteX, int siteY, bool isEast)
        {
            _expansionSites.Add(new ExpansionSite(siteX, siteY, isMain: false, isRich: true));
            int sx = isEast ? -1 : 1;

            // 서/동 멀티 고지대 [11..38, 114..141] 내부 외곽선
            int[,] aOffsets = { { -10_000, -7_500 }, { -11_000, -2_500 }, { -11_000, 2_500 }, { -10_000, 7_500 } };
            for (int i = 0; i < aOffsets.GetLength(0); i++)
                AddResourceNode(siteX + sx * aOffsets[i, 0], siteY + aOffsets[i, 1], 3000, true, ResourceType.TypeA);

            int[,] bOffsets = { { -5_000, -10_500 }, { -5_000, 10_500 }, { 6_500, -10_500 } };
            for (int i = 0; i < bOffsets.GetLength(0); i++)
                AddResourceNode(siteX + sx * bOffsets[i, 0], siteY + bOffsets[i, 1], 3000, true, ResourceType.TypeB);
        }

        private void AddResourceNode(int xMm, int yMm, int amount, bool isRich, ResourceType type)
        {
            _resourceNodes.Add(new ResourceNode
            {
                Id = _nextResourceId++,
                Xmm = xMm,
                Ymm = yMm,
                Remaining = amount,
                MaxAmount = amount,
                IsRich = isRich,
                Type = type,
                OccupiedByUnitId = -1,
            });
        }

        /// <summary>규칙 7: 본진 건물 1개와 일꾼 유닛 1기로 시작합니다.</summary>
        private void SpawnStartingForce(int playerId, int baseX, int baseY, int dirX, int dirY)
        {
            SpawnUnit(playerId, UnitKind.Base, baseX, baseY);

            // 초기 일꾼 1기 → 가장 가까운 A타입 자원 노드로 자동 채집 시작
            var w1 = SpawnUnit(playerId, UnitKind.Worker, baseX - dirX * 3_800, baseY - dirY * 1_600);
            AssignWorkerToBestResource(w1, ResourceType.TypeA, baseX, baseY);
        }

        public UnitState SpawnUnit(int ownerId, UnitKind kind, int xMm, int yMm, bool underConstruction = false, bool ejectOverlapping = true)
        {
            bool isBldg = IsBuilding(kind);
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
                    hp = 1600; speed = 0; range = 10_500; dmg = 16; cd = 14; radius = GetUnitRadiusMm(kind); turnRate = 0; break;
                case UnitKind.Barracks:
                    hp = 750; speed = 0; range = 0; dmg = 0; cd = 0; radius = GetUnitRadiusMm(kind); turnRate = 0; break;
                case UnitKind.Range:
                    hp = 700; speed = 0; range = 0; dmg = 0; cd = 0; radius = GetUnitRadiusMm(kind); turnRate = 0; break;
                case UnitKind.Factory:
                    hp = 900; speed = 0; range = 0; dmg = 0; cd = 0; radius = GetUnitRadiusMm(kind); turnRate = 0; break;
                case UnitKind.Turret:
                    hp = 480; speed = 0; range = 12_000; dmg = 20; cd = 12; radius = GetUnitRadiusMm(kind); turnRate = 18; break;
                case UnitKind.Worker:
                    hp = 65; speed = 410; range = 2_600; dmg = 5; cd = 16; radius = GetUnitRadiusMm(kind); turnRate = 24; break;
                case UnitKind.Ranger:
                    hp = 80; speed = 380; range = 11_000; dmg = 13; cd = 14; radius = GetUnitRadiusMm(kind); turnRate = 20; break;
                case UnitKind.Heavy:
                    hp = 330; speed = 250; range = 6_400; dmg = 34; cd = 18; radius = GetUnitRadiusMm(kind); turnRate = 11; break;
                default: // Infantry (생체 돌격병)
                    hp = 120; speed = 430; range = 3_800; dmg = 13; cd = 11; radius = GetUnitRadiusMm(kind); turnRate = 24; break;
            }

            int initFacing = (isBldg && kind != UnitKind.Turret) ? 0 : IntAtan2Deg(MapWidthMm / 2 - xMm, MapHeightMm / 2 - yMm);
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
                CarryType = ResourceType.TypeA,
                DesiredResourceType = ResourceType.TypeA,
                IsWaitingForResource = false,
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

        private void ReleaseWorkerResourceLock(UnitState u)
        {
            if (u == null) return;
            for (int i = 0; i < _resourceNodes.Count; i++)
            {
                if (_resourceNodes[i].OccupiedByUnitId == u.Id)
                    _resourceNodes[i].OccupiedByUnitId = -1;
            }
        }

        private void ValidateResourceOccupancy()
        {
            for (int i = 0; i < _resourceNodes.Count; i++)
            {
                var node = _resourceNodes[i];
                if (node.OccupiedByUnitId < 0) continue;
                if (node.Remaining <= 0)
                {
                    node.OccupiedByUnitId = -1;
                    continue;
                }
                var occ = FindUnit(node.OccupiedByUnitId);
                if (occ == null || occ.Hp <= 0 || occ.Kind != UnitKind.Worker ||
                    occ.Order != UnitOrder.Gather || occ.TargetResourceId != node.Id ||
                    occ.CarryAmount > 0)
                {
                    node.OccupiedByUnitId = -1;
                }
            }
        }

        private int GetNodeRemainingWorkTicks(ResourceNode node)
        {
            if (node == null || node.OccupiedByUnitId < 0) return 0;
            var occ = FindUnit(node.OccupiedByUnitId);
            if (occ == null || occ.Hp <= 0) return 0;
            int total = GetGatherDurationTicks(node.Type);
            int rem = total - occ.GatherWorkTicks;
            return rem < 1 ? 1 : rem;
        }

        /// <summary>
        /// 규칙 1·2 핵심 탐색기:
        /// 1) 지정 반경(또는 전역)에서 지정 타입의 미점유(빈) 자원 중 가장 가까운 안전 자원을 우선 선택.
        /// 2) 빈 자원이 없다면 해당 클러스터/범위에서 채집이 가장 일찍 끝나는(남은 틱 최소) 자원을 선택.
        /// </summary>
        public ResourceNode FindBestResourceNode(
            int fromXmm,
            int fromYmm,
            ResourceType? requiredType = null,
            int maxDistMm = 400_000,
            int ownerIdForSafety = 0,
            int workerId = -1,
            int clusterLimitMm = 30_000)
        {
            long maxD2 = (long)maxDistMm * maxDistMm;
            long clusterD2 = (long)clusterLimitMm * clusterLimitMm;

            // 1단계: 현재 거점(클러스터 반경 내)에서 빈 자원 우선 탐색
            ResourceNode bestFreeLocal = null;
            long bestFreeLocalD2 = long.MaxValue;
            ResourceNode bestEarliestLocal = null;
            int bestEarliestLocalRem = int.MaxValue;
            long bestEarliestLocalD2 = long.MaxValue;

            // 2단계: 전역 안전 빈 자원 / 전역 최단 완료 자원 (로컬 고갈 시 멀티로 확장)
            ResourceNode bestFreeGlobal = null;
            long bestFreeGlobalD2 = long.MaxValue;
            ResourceNode bestEarliestGlobal = null;
            int bestEarliestGlobalRem = int.MaxValue;
            long bestEarliestGlobalD2 = long.MaxValue;

            // 3단계: 안전하지 않더라도 존재하는 최후 폴백
            ResourceNode bestFallback = null;
            long bestFallbackD2 = long.MaxValue;

            for (int i = 0; i < _resourceNodes.Count; i++)
            {
                var n = _resourceNodes[i];
                if (n.Remaining <= 0) continue;
                if (requiredType.HasValue && n.Type != requiredType.Value) continue;

                long dx = n.Xmm - fromXmm;
                long dy = n.Ymm - fromYmm;
                long d2 = dx * dx + dy * dy;
                if (d2 > maxD2) continue;

                if (d2 < bestFallbackD2 || (d2 == bestFallbackD2 && bestFallback != null && n.Id < bestFallback.Id))
                {
                    bestFallbackD2 = d2;
                    bestFallback = n;
                }

                if (ownerIdForSafety > 0 && IsNearEnemyBase(ownerIdForSafety, n.Xmm, n.Ymm))
                    continue;

                bool isFree = n.OccupiedByUnitId < 0 || (workerId > 0 && n.OccupiedByUnitId == workerId);
                int remTicks = isFree ? 0 : GetNodeRemainingWorkTicks(n);

                if (d2 <= clusterD2)
                {
                    if (isFree)
                    {
                        if (d2 < bestFreeLocalD2 || (d2 == bestFreeLocalD2 && bestFreeLocal != null && n.Id < bestFreeLocal.Id))
                        {
                            bestFreeLocalD2 = d2;
                            bestFreeLocal = n;
                        }
                    }
                    else
                    {
                        if (remTicks < bestEarliestLocalRem ||
                            (remTicks == bestEarliestLocalRem && (d2 < bestEarliestLocalD2 || (d2 == bestEarliestLocalD2 && bestEarliestLocal != null && n.Id < bestEarliestLocal.Id))))
                        {
                            bestEarliestLocalRem = remTicks;
                            bestEarliestLocalD2 = d2;
                            bestEarliestLocal = n;
                        }
                    }
                }

                if (isFree)
                {
                    if (d2 < bestFreeGlobalD2 || (d2 == bestFreeGlobalD2 && bestFreeGlobal != null && n.Id < bestFreeGlobal.Id))
                    {
                        bestFreeGlobalD2 = d2;
                        bestFreeGlobal = n;
                    }
                }
                else
                {
                    if (remTicks < bestEarliestGlobalRem ||
                        (remTicks == bestEarliestGlobalRem && (d2 < bestEarliestGlobalD2 || (d2 == bestEarliestGlobalD2 && bestEarliestGlobal != null && n.Id < bestEarliestGlobal.Id))))
                    {
                        bestEarliestGlobalRem = remTicks;
                        bestEarliestGlobalD2 = d2;
                        bestEarliestGlobal = n;
                    }
                }
            }

            // 로컬 클러스터에 빈 자원이 있으면 즉시 채집, 모두 점유 중이면 로컬에서 가장 일찍 끝나는 자원 근처 대기!
            if (bestFreeLocal != null) return bestFreeLocal;
            if (bestEarliestLocal != null) return bestEarliestLocal;
            if (bestFreeGlobal != null) return bestFreeGlobal;
            if (bestEarliestGlobal != null) return bestEarliestGlobal;
            return bestFallback;
        }

        public ResourceNode FindNearestResourceNode(int fromXmm, int fromYmm, int maxDistMm = 400_000, int ownerIdForSafety = 0, ResourceType? requiredType = null)
        {
            return FindBestResourceNode(fromXmm, fromYmm, requiredType, maxDistMm, ownerIdForSafety, workerId: -1, clusterLimitMm: 30_000);
        }

        private bool IsNearEnemyBase(int myPlayerId, int xMm, int yMm)
        {
            const long dangerR2 = 28_000L * 28_000L;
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
            if (!IsBuilding(kind)) return false;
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
                long minD = radius + u.RadiusMm + 2_400;
                long dx = u.Xmm - xMm, dy = u.Ymm - yMm;
                if (dx * dx + dy * dy < minD * minD) return false;
            }

            for (int i = 0; i < _resourceNodes.Count; i++)
            {
                var n = _resourceNodes[i];
                if (n.Remaining <= 0) continue;
                long minD = radius + 2_000;
                long dx = n.Xmm - xMm, dy = n.Ymm - yMm;
                if (dx * dx + dy * dy < minD * minD) return false;
            }
            return true;
        }

        private void AssignWorkerToBestResource(UnitState w, ResourceType preferredType, int refXmm, int refYmm)
        {
            if (w == null || w.Kind != UnitKind.Worker || w.Hp <= 0) return;
            ReleaseWorkerResourceLock(w);
            w.IsWaitingForResource = false;

            var node = FindBestResourceNode(refXmm, refYmm, preferredType, 400_000, w.OwnerId, w.Id)
                    ?? FindBestResourceNode(refXmm, refYmm, null, 400_000, w.OwnerId, w.Id);
            if (node == null)
            {
                w.Order = UnitOrder.Idle;
                w.TargetResourceId = -1;
                return;
            }
            w.Order = UnitOrder.Gather;
            w.UseFlowField = false;
            w.TargetResourceId = node.Id;
            w.DesiredResourceType = node.Type;
            w.TargetUnitId = -1;
            w.GatherWorkTicks = 0;
            w.StuckTicks = 0;
            Terrain.FindPath(w.Xmm, w.Ymm, node.Xmm, node.Ymm, w.Path);
            w.PathIndex = 0;
            w.NextRepathTick = 0;
        }

        private void AssignWorkerToNearestResource(UnitState w)
        {
            if (w == null || w.Kind != UnitKind.Worker || w.Hp <= 0) return;
            var myBase = FindNearestBase(w.OwnerId, w.Xmm, w.Ymm, completedOnly: true) ?? FindBase(w.OwnerId);
            int refX = myBase != null ? myBase.Xmm : w.Xmm;
            int refY = myBase != null ? myBase.Ymm : w.Ymm;
            AssignWorkerToBestResource(w, w.DesiredResourceType, refX, refY);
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

        public UnitState FindNearestBase(int ownerId, int fromXmm, int fromYmm, bool completedOnly = true)
        {
            UnitState best = null;
            long bestD2 = long.MaxValue;
            for (int i = 0; i < _units.Count; i++)
            {
                var u = _units[i];
                if (u.OwnerId != ownerId || u.Kind != UnitKind.Base || u.Hp <= 0) continue;
                if (completedOnly && u.IsUnderConstruction) continue;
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

            // 하이브리드 분기: 중·장거리 이동(분대 >=22m, 단독 >=36m)은 공유 Flow Field, 근거리 전술 기동은 직선/국소 A*
            long sumX = 0, sumY = 0;
            int validCount = 0;
            for (int i = 0; i < unitIds.Length; i++)
            {
                var u = FindUnit(unitIds[i]);
                if (u == null || u.OwnerId != playerId || u.Hp <= 0 || IsBuilding(u.Kind)) continue;
                sumX += u.Xmm;
                sumY += u.Ymm;
                validCount++;
            }
            if (validCount == 0) return;

            long avgDx = targetX - (sumX / validCount);
            long avgDy = targetY - (sumY / validCount);
            long avgDistSq = avgDx * avgDx + avgDy * avgDy;
            bool useFlowField = (validCount >= 2 && avgDistSq >= 22_000L * 22_000L) || avgDistSq >= 36_000L * 36_000L;

            var sharedGoalTile = useFlowField
                ? Terrain.FindNearestPassableTile(targetX / TerrainMap.TileSizeMm, targetY / TerrainMap.TileSizeMm)
                : default;

            int cols = Math.Max(1, IntSqrt(unitIds.Length));
            const int spacing = 2_100;

            for (int i = 0; i < unitIds.Length; i++)
            {
                var u = FindUnit(unitIds[i]);
                if (u == null || u.OwnerId != playerId || u.Hp <= 0 || IsBuilding(u.Kind)) continue;
                ReleaseWorkerResourceLock(u);
                u.IsWaitingForResource = false;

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

                if (useFlowField)
                {
                    u.UseFlowField = true;
                    u.FlowGoalX = sharedGoalTile.X;
                    u.FlowGoalY = sharedGoalTile.Y;
                    int lane = col - cols / 2;
                    u.FormationLane = (sbyte)Clamp(lane, -2, 2);
                    u.Path.Clear();
                    u.PathIndex = 0;
                    u.NextRepathTick = 0;
                }
                else
                {
                    u.UseFlowField = false;
                    Terrain.FindPath(u.Xmm, u.Ymm, u.TargetXmm, u.TargetYmm, u.Path);
                    u.PathIndex = 0;
                    u.NextRepathTick = 0;
                }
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
                ReleaseWorkerResourceLock(u);
                u.IsWaitingForResource = false;
                u.UseFlowField = false;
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
                ReleaseWorkerResourceLock(u);
                u.IsWaitingForResource = false;
                u.UseFlowField = false;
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
            var primaryNode = FindResourceNode(resourceNodeId);
            if (primaryNode == null || primaryNode.Remaining <= 0) return;

            HashSet<int> batchAssigned = unitIds.Length > 1 ? new HashSet<int>() : null;

            for (int i = 0; i < unitIds.Length; i++)
            {
                var u = FindUnit(unitIds[i]);
                if (u == null || u.OwnerId != playerId || u.Hp <= 0 || u.Kind != UnitKind.Worker) continue;

                ResourceNode targetNode = primaryNode;
                if (batchAssigned != null && i > 0)
                {
                    // 다수 일꾼을 한 자원에 우클릭 시 동일 클러스터 내 빈 자원으로 자연 분산 (모두 점유면 최단 완료 자원 선택)
                    ResourceNode freeInCluster = null;
                    long bestD2 = long.MaxValue;
                    for (int ni = 0; ni < _resourceNodes.Count; ni++)
                    {
                        var n = _resourceNodes[ni];
                        if (n.Remaining <= 0 || n.Type != primaryNode.Type) continue;
                        if (n.OccupiedByUnitId >= 0 && n.OccupiedByUnitId != u.Id) continue;
                        if (batchAssigned.Contains(n.Id)) continue;
                        long cdx = n.Xmm - primaryNode.Xmm, cdy = n.Ymm - primaryNode.Ymm;
                        if (cdx * cdx + cdy * cdy > 28_000L * 28_000L) continue;
                        long udx = n.Xmm - u.Xmm, udy = n.Ymm - u.Ymm;
                        long d2 = udx * udx + udy * udy;
                        if (d2 < bestD2 || (d2 == bestD2 && freeInCluster != null && n.Id < freeInCluster.Id))
                        {
                            bestD2 = d2;
                            freeInCluster = n;
                        }
                    }
                    if (freeInCluster != null)
                        targetNode = freeInCluster;
                    else
                        targetNode = FindBestResourceNode(primaryNode.Xmm, primaryNode.Ymm, primaryNode.Type, 400_000, playerId, u.Id, 28_000) ?? primaryNode;
                }

                batchAssigned?.Add(targetNode.Id);

                if (u.TargetResourceId != targetNode.Id)
                    ReleaseWorkerResourceLock(u);
                u.IsWaitingForResource = false;
                u.UseFlowField = false;
                u.Order = UnitOrder.Gather;
                u.TargetResourceId = targetNode.Id;
                u.DesiredResourceType = targetNode.Type;
                u.TargetUnitId = -1;
                u.GatherWorkTicks = 0;
                Terrain.FindPath(u.Xmm, u.Ymm, targetNode.Xmm, targetNode.Ymm, u.Path);
                u.PathIndex = 0;
                u.NextRepathTick = 0;
            }
        }

        public void IssueBuild(int playerId, int[] unitIds, int buildingTypeId, int targetXmm, int targetYmm)
        {
            if (_winnerPlayerId != 0) return;
            var kind = (UnitKind)buildingTypeId;
            if (!IsBuilding(kind)) return;

            GetUnitCost(kind, out int costA, out int costB);
            if (!CanAfford(playerId, costA, costB)) return;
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
                    if (u.Order == UnitOrder.Construct) d2 += 5_000_000_000L;
                    if (d2 < bestD2 || (d2 == bestD2 && best != null && u.Id < best.Id))
                    {
                        bestD2 = d2;
                        best = u;
                    }
                }
                if (best != null) builders.Add(best);
            }
            if (builders.Count == 0) return;

            SpendResources(playerId, costA, costB);
            var bldg = SpawnUnit(playerId, kind, targetXmm, targetYmm, underConstruction: true);

            for (int i = 0; i < builders.Count; i++)
            {
                var w = builders[i];
                ReleaseWorkerResourceLock(w);
                w.IsWaitingForResource = false;
                w.UseFlowField = false;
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
                ReleaseWorkerResourceLock(u);
                u.IsWaitingForResource = false;
                u.UseFlowField = false;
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

            GetUnitCost(kind, out int costA, out int costB);
            if (!CanAfford(playerId, costA, costB)) return;
            if (CountUnitsIncludingQueued(playerId) >= MaxUnitsPerPlayer) return;
            if (kind == UnitKind.Worker && CountUnitsOfKindIncludingQueued(playerId, UnitKind.Worker) >= MaxWorkersPerPlayer) return;

            // 규칙 5·8: 전용 완공 생산 건물 중 대기열이 가장 짧은 건물을 결정론적으로 선택해 생산 큐에 등록
            UnitKind producerKind = GetProducerBuilding(kind);
            UnitState bestProducer = null;
            int bestQueueLen = int.MaxValue;
            int bestRemTicks = int.MaxValue;

            for (int i = 0; i < _units.Count; i++)
            {
                var u = _units[i];
                if (u.OwnerId != playerId || u.Hp <= 0 || u.Kind != producerKind || u.IsUnderConstruction) continue;
                if (u.TrainQueue.Count >= MaxTrainQueue) continue;

                int qLen = u.TrainQueue.Count;
                int rem = qLen > 0 ? Math.Max(0, u.TrainTotalTicks - u.TrainProgress) : 0;
                if (qLen < bestQueueLen ||
                    (qLen == bestQueueLen && (rem < bestRemTicks || (rem == bestRemTicks && bestProducer != null && u.Id < bestProducer.Id))))
                {
                    bestQueueLen = qLen;
                    bestRemTicks = rem;
                    bestProducer = u;
                }
            }
            if (bestProducer == null) return;

            SpendResources(playerId, costA, costB);
            bestProducer.TrainQueue.Add(kind);
            if (bestProducer.TrainQueue.Count == 1)
            {
                bestProducer.TrainProgress = 0;
                bestProducer.TrainTotalTicks = GetUnitTrainTicks(kind, playerId);
            }
        }

        public void IssueTrainAtBuilding(int playerId, int buildingId)
        {
            if (_winnerPlayerId != 0) return;
            var b = FindUnit(buildingId);
            if (b == null || b.Hp <= 0 || b.OwnerId != playerId || b.IsUnderConstruction) return;
            if (b.TrainQueue.Count >= MaxTrainQueue) return;

            UnitKind kind;
            switch (b.Kind)
            {
                case UnitKind.Base: kind = UnitKind.Worker; break;
                case UnitKind.Barracks: kind = UnitKind.Infantry; break;
                case UnitKind.Range: kind = UnitKind.Ranger; break;
                case UnitKind.Factory: kind = UnitKind.Heavy; break;
                default: return;
            }

            GetUnitCost(kind, out int costA, out int costB);
            if (!CanAfford(playerId, costA, costB)) return;
            if (CountUnitsIncludingQueued(playerId) >= MaxUnitsPerPlayer) return;
            if (kind == UnitKind.Worker && CountUnitsOfKindIncludingQueued(playerId, UnitKind.Worker) >= MaxWorkersPerPlayer) return;

            SpendResources(playerId, costA, costB);
            b.TrainQueue.Add(kind);
            if (b.TrainQueue.Count == 1)
            {
                b.TrainProgress = 0;
                b.TrainTotalTicks = GetUnitTrainTicks(kind, playerId);
            }
        }

        private void UpdateBuildingProduction(UnitState spawner)
        {
            if (spawner.TrainQueue.Count == 0) return;
            if (spawner.TrainTotalTicks <= 0)
                spawner.TrainTotalTicks = GetUnitTrainTicks(spawner.TrainQueue[0], spawner.OwnerId);

            spawner.TrainProgress++;
            if (spawner.TrainProgress < spawner.TrainTotalTicks) return;

            var kind = spawner.TrainQueue[0];
            spawner.TrainQueue.RemoveAt(0);

            int dirX = spawner.Xmm < MapWidthMm / 2 ? 1 : -1;
            int dirY = spawner.Ymm < MapHeightMm / 2 ? 1 : -1;
            int unitRad = GetUnitRadiusMm(kind);
            int spawnDist = spawner.RadiusMm + unitRad + 950;
            int sx = spawner.Xmm + dirX * spawnDist + _rng.Range(-700, 701);
            int sy = spawner.Ymm + dirY * spawnDist + _rng.Range(-700, 701);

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
            var spawned = SpawnUnit(spawner.OwnerId, kind, sx, sy);

            if (kind == UnitKind.Worker)
            {
                // 새로 생산된 일꾼은 정책에 맞춰 A/B 자동 채집 투입
                var wantType = GetDesiredGatherTypeForPlayer(spawner.OwnerId);
                AssignWorkerToBestResource(spawned, wantType, spawner.Xmm, spawner.Ymm);
            }
            else if (IsCombatUnit(kind) && spawner.OwnerId >= 1 && spawner.OwnerId <= 4)
            {
                var auto = _playerAuto[spawner.OwnerId];
                if (auto.HasRally)
                {
                    IssueMove(spawner.OwnerId, new[] { spawned.Id }, auto.RallyXmm, auto.RallyYmm, attackMove: true);
                }
                else if (auto.AutoOpsEnabled && auto.AutoJoin)
                {
                    // 주력 전투 부대 중심으로 자동 합류
                    long sxSum = 0, sySum = 0;
                    int cnt = 0;
                    for (int i = 0; i < _units.Count; i++)
                    {
                        var other = _units[i];
                        if (other.Id != spawned.Id && other.OwnerId == spawner.OwnerId && other.Hp > 0 && IsCombatUnit(other.Kind))
                        {
                            sxSum += other.Xmm;
                            sySum += other.Ymm;
                            cnt++;
                        }
                    }
                    if (cnt > 0)
                        IssueMove(spawner.OwnerId, new[] { spawned.Id }, (int)(sxSum / cnt), (int)(sySum / cnt), attackMove: true);
                }
            }

            if (spawner.TrainQueue.Count > 0)
            {
                spawner.TrainProgress = 0;
                spawner.TrainTotalTicks = GetUnitTrainTicks(spawner.TrainQueue[0], spawner.OwnerId);
            }
            else
            {
                spawner.TrainProgress = 0;
                spawner.TrainTotalTicks = 0;
            }
        }

        public void IssueHealAbility(int playerId, int[] unitIds)
        {
            if (_winnerPlayerId != 0 || unitIds == null || unitIds.Length == 0) return;
            if (!CanAfford(playerId, HealCostA, HealCostB)) return;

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
                SpendResources(playerId, HealCostA, HealCostB);
        }

        public void IssueHoldPosition(int playerId, int[] unitIds)
        {
            if (unitIds == null) return;
            for (int i = 0; i < unitIds.Length; i++)
            {
                var u = FindUnit(unitIds[i]);
                if (u == null || u.OwnerId != playerId || u.Hp <= 0 || IsBuilding(u.Kind)) continue;
                ReleaseWorkerResourceLock(u);
                u.IsWaitingForResource = false;
                u.UseFlowField = false;
                u.Order = UnitOrder.HoldPosition;
                u.TargetUnitId = -1;
                u.Path.Clear();
                u.PathIndex = 0;
            }
        }

        public void IssuePatrol(int playerId, int[] unitIds, int targetX, int targetY)
        {
            if (unitIds == null || unitIds.Length == 0) return;
            targetX = Clamp(targetX, 1_000, MapWidthMm - 1_000);
            targetY = Clamp(targetY, 1_000, MapHeightMm - 1_000);
            var safeTile = Terrain.FindNearestPassableTile(targetX / TerrainMap.TileSizeMm, targetY / TerrainMap.TileSizeMm);
            int gx = safeTile.X * TerrainMap.TileSizeMm + 500;
            int gy = safeTile.Y * TerrainMap.TileSizeMm + 500;

            for (int i = 0; i < unitIds.Length; i++)
            {
                var u = FindUnit(unitIds[i]);
                if (u == null || u.OwnerId != playerId || u.Hp <= 0 || IsBuilding(u.Kind)) continue;
                ReleaseWorkerResourceLock(u);
                u.IsWaitingForResource = false;
                u.UseFlowField = false;
                u.Order = UnitOrder.Patrol;
                u.PatrolAnchorXmm = u.Xmm;
                u.PatrolAnchorYmm = u.Ymm;
                u.TargetXmm = gx;
                u.TargetYmm = gy;
                u.TargetUnitId = -1;
                Terrain.FindPath(u.Xmm, u.Ymm, gx, gy, u.Path);
                u.PathIndex = 0;
                u.NextRepathTick = 0;
            }
        }

        public void IssueFormationOrRetreat(int playerId, int[] unitIds, byte mode)
        {
            if (unitIds == null || unitIds.Length == 0) return;
            var list = new List<UnitState>(unitIds.Length);
            long sumX = 0, sumY = 0;
            for (int i = 0; i < unitIds.Length; i++)
            {
                var u = FindUnit(unitIds[i]);
                if (u == null || u.OwnerId != playerId || u.Hp <= 0 || IsBuilding(u.Kind)) continue;
                list.Add(u);
                sumX += u.Xmm;
                sumY += u.Ymm;
            }
            if (list.Count == 0) return;

            int cx = (int)(sumX / list.Count);
            int cy = (int)(sumY / list.Count);

            if (mode == 2) // 후퇴: 최인접 아군 본진으로 안전 이탈
            {
                var b = FindNearestBase(playerId, cx, cy, completedOnly: true) ?? FindBase(playerId);
                if (b == null) return;
                int rx = Clamp(b.Xmm + (cx >= b.Xmm ? 5_000 : -5_000), 2_000, MapWidthMm - 2_000);
                int ry = Clamp(b.Ymm + (cy >= b.Ymm ? 5_000 : -5_000), 2_000, MapHeightMm - 2_000);
                IssueMove(playerId, unitIds, rx, ry, attackMove: false);
                return;
            }

            if (mode == 0) // 산개: 중심에서 방사형 확장
            {
                for (int i = 0; i < list.Count; i++)
                {
                    var u = list[i];
                    long dx = u.Xmm - cx;
                    long dy = u.Ymm - cy;
                    int d = IntSqrt(dx * dx + dy * dy);
                    int tx, ty;
                    if (d < 400)
                    {
                        int[,] dirs = { { 1, 0 }, { -1, 0 }, { 0, 1 }, { 0, -1 }, { 1, 1 }, { -1, 1 }, { 1, -1 }, { -1, -1 } };
                        tx = cx + dirs[i % 8, 0] * 7_500;
                        ty = cy + dirs[i % 8, 1] * 7_500;
                    }
                    else
                    {
                        tx = cx + (int)(dx * 8_500 / d);
                        ty = cy + (int)(dy * 8_500 / d);
                    }
                    IssueMove(playerId, new[] { u.Id }, tx, ty, attackMove: false);
                }
            }
            else // 전열 정렬: 보병 앞 · 전차 중 · 원거리 뒤
            {
                var enemyBase = FindNearestEnemyBase(playerId, cx, cy);
                int fx = enemyBase != null ? (enemyBase.Xmm >= cx ? 1 : -1) : 1;
                int fy = enemyBase != null ? (enemyBase.Ymm >= cy ? 1 : -1) : 1;
                int iInf = 0, iHvy = 0, iRng = 0;
                for (int i = 0; i < list.Count; i++)
                {
                    var u = list[i];
                    int rankOffset = u.Kind == UnitKind.Infantry ? 4_200 : (u.Kind == UnitKind.Heavy ? 600 : -3_800);
                    int slot = u.Kind == UnitKind.Infantry ? iInf++ : (u.Kind == UnitKind.Heavy ? iHvy++ : iRng++);
                    int side = ((slot % 2 == 0) ? 1 : -1) * ((slot + 1) / 2) * 2_400;
                    int tx = cx + fx * rankOffset - fy * side;
                    int ty = cy + fy * rankOffset + fx * side;
                    IssueMove(playerId, new[] { u.Id }, tx, ty, attackMove: false);
                }
            }
        }

        public void IssueSetRally(int playerId, int targetXmm, int targetYmm)
        {
            if (playerId < 1 || playerId > 4) return;
            var auto = _playerAuto[playerId];
            auto.HasRally = true;
            auto.RallyXmm = Clamp(targetXmm, 2_000, MapWidthMm - 2_000);
            auto.RallyYmm = Clamp(targetYmm, 2_000, MapHeightMm - 2_000);
        }

        public void IssueCancelOrDestroyBuilding(int playerId, int buildingId)
        {
            if (_winnerPlayerId != 0) return;
            var b = FindUnit(buildingId);
            if (b == null || b.Hp <= 0 || b.OwnerId != playerId || !IsBuilding(b.Kind)) return;
            if (b.Kind == UnitKind.Base && CountUnitsOfKind(playerId, UnitKind.Base) <= 1) return;

            if (b.IsUnderConstruction)
            {
                GetUnitCost(b.Kind, out int cA, out int cB);
                _resourceA[playerId] = GetResourceA(playerId) + (cA * 75 / 100);
                _resourceB[playerId] = GetResourceB(playerId) + (cB * 75 / 100);
            }

            b.Hp = 0;
            Terrain.SetBuildingBlocked(b.Xmm, b.Ymm, b.RadiusMm, false);
        }

        public void IssueRepairBuilding(int playerId, int buildingId)
        {
            if (_winnerPlayerId != 0) return;
            var b = FindUnit(buildingId);
            if (b == null || b.Hp <= 0 || b.OwnerId != playerId || !IsBuilding(b.Kind) || b.IsUnderConstruction) return;
            if (b.Hp >= b.MaxHp) return;
            const int repairCostA = 30;
            if (!CanAfford(playerId, repairCostA, 0)) return;
            SpendResources(playerId, repairCostA, 0);
            b.Hp = Math.Min(b.MaxHp, b.Hp + 250);
        }

        public void IssueAutoConstructAssist(int playerId, int buildingId)
        {
            var b = FindUnit(buildingId);
            if (b == null || b.Hp <= 0 || b.OwnerId != playerId || !b.IsUnderConstruction) return;
            UnitState best = null;
            long bestD2 = long.MaxValue;
            for (int i = 0; i < _units.Count; i++)
            {
                var u = _units[i];
                if (u.OwnerId != playerId || u.Hp <= 0 || u.Kind != UnitKind.Worker) continue;
                if (u.Order == UnitOrder.Construct && u.TargetUnitId == buildingId) continue;
                long dx = u.Xmm - b.Xmm, dy = u.Ymm - b.Ymm;
                long d2 = dx * dx + dy * dy;
                if (d2 < bestD2 || (d2 == bestD2 && best != null && u.Id < best.Id))
                {
                    bestD2 = d2;
                    best = u;
                }
            }
            if (best != null)
                IssueConstructAssist(playerId, new[] { best.Id }, buildingId);
        }

        public void IssueToggleBuildingAutoProd(int playerId, int buildingId)
        {
            var b = FindUnit(buildingId);
            if (b == null || b.Hp <= 0 || b.OwnerId != playerId || !IsBuilding(b.Kind)) return;
            b.AutoProductionDisabled = !b.AutoProductionDisabled;
        }

        public void IssueSetAutoPolicy(int playerId, byte[] payload)
        {
            if (playerId < 1 || playerId > 4 || payload == null || payload.Length < 8) return;
            var a = _playerAuto[playerId];
            a.AutoOpsEnabled = payload[0] != 0;
            a.GatherPolicy = (AutoGatherPolicy)Clamp(payload[1], 0, 3);
            a.SaveMode = payload[2] != 0;
            a.AutoWorker = payload[3] != 0;
            a.AutoJoin = payload[4] != 0;
            a.InfantryWeight = Clamp(payload[5], 0, 3);
            a.RangerWeight = Clamp(payload[6], 0, 3);
            a.HeavyWeight = Clamp(payload[7], 0, 3);
        }

        public void IssueResearchAction(int playerId, byte[] payload)
        {
            if (_winnerPlayerId != 0 || playerId < 1 || playerId > 4 || payload == null || payload.Length < 2) return;
            var a = _playerAuto[playerId];
            byte action = payload[0];
            if (action == 1)
            {
                if (a.ResearchQueue.Count > 0) a.ResearchQueue.RemoveAt(a.ResearchQueue.Count - 1);
                return;
            }
            if (action == 2)
            {
                a.ResearchQueue.Clear();
                return;
            }

            int kindInt = Clamp(payload[1], 0, 3);
            var kind = (ResearchKind)kindInt;
            int curLv = a.GetResearchLevel(kind);
            if (curLv >= 3) return;
            if (a.ActiveResearchKind == kindInt || a.ResearchQueue.Contains(kindInt)) return;

            if (a.ActiveResearchKind < 0)
            {
                GetResearchInfo(kind, curLv + 1, out int cA, out int cB, out int dur);
                if (CanAfford(playerId, cA, cB))
                {
                    SpendResources(playerId, cA, cB);
                    a.ActiveResearchKind = kindInt;
                    a.ResearchProgress = 0;
                    a.ResearchTotalTicks = dur;
                    return;
                }
            }
            if (a.ResearchQueue.Count < 3)
                a.ResearchQueue.Add(kindInt);
        }

        public void IssueSetStance(int playerId, int[] unitIds, UnitStance stance)
        {
            if (unitIds == null) return;
            for (int i = 0; i < unitIds.Length; i++)
            {
                var u = FindUnit(unitIds[i]);
                if (u == null || u.OwnerId != playerId || u.Hp <= 0 || IsBuilding(u.Kind)) continue;
                u.Stance = stance;
            }
        }

        private ResourceType GetDesiredGatherTypeForPlayer(int playerId)
        {
            int aWorkers = CountWorkersByResourceType(playerId, ResourceType.TypeA);
            int bWorkers = CountWorkersByResourceType(playerId, ResourceType.TypeB);
            int total = aWorkers + bWorkers + 1;

            int targetAPct = 67;
            if (playerId >= 1 && playerId <= 4)
            {
                var auto = _playerAuto[playerId];
                switch (auto.GatherPolicy)
                {
                    case AutoGatherPolicy.FocusA: targetAPct = 80; break;
                    case AutoGatherPolicy.Balanced: targetAPct = 50; break;
                    case AutoGatherPolicy.FocusB: targetAPct = 28; break;
                    default:
                        if (auto.AutoOpsEnabled)
                        {
                            int sumA = 40 + auto.InfantryWeight * 50 + auto.RangerWeight * 65 + auto.HeavyWeight * 50;
                            int sumB = 5 + auto.RangerWeight * 20 + auto.HeavyWeight * 100;
                            targetAPct = Clamp(sumA * 100 / Math.Max(1, sumA + sumB), 28, 85);
                        }
                        break;
                }
            }

            return (aWorkers * 100 / total) < targetAPct ? ResourceType.TypeA : ResourceType.TypeB;
        }

        private void UpdateResearchAndAutoOps(int tick)
        {
            for (int p = 1; p <= 4; p++)
            {
                var a = _playerAuto[p];

                // 1) 진행 중인 연구 업데이트
                if (a.ActiveResearchKind >= 0)
                {
                    a.ResearchProgress++;
                    if (a.ResearchProgress >= a.ResearchTotalTicks)
                    {
                        a.IncrementResearchLevel((ResearchKind)a.ActiveResearchKind);
                        a.ActiveResearchKind = -1;
                        a.ResearchProgress = 0;
                        a.ResearchTotalTicks = 0;
                    }
                }
                if (a.ActiveResearchKind < 0 && a.ResearchQueue.Count > 0)
                {
                    var nextKind = (ResearchKind)a.ResearchQueue[0];
                    int curLv = a.GetResearchLevel(nextKind);
                    if (curLv >= 3)
                    {
                        a.ResearchQueue.RemoveAt(0);
                    }
                    else
                    {
                        GetResearchInfo(nextKind, curLv + 1, out int cA, out int cB, out int dur);
                        if (CanAfford(p, cA, cB))
                        {
                            SpendResources(p, cA, cB);
                            a.ResearchQueue.RemoveAt(0);
                            a.ActiveResearchKind = (int)nextKind;
                            a.ResearchProgress = 0;
                            a.ResearchTotalTicks = dur;
                        }
                    }
                }

                // 2) 자동 채집/자동 생산 정책 (10틱=0.5초마다 결정론적 1회 평가)
                if (!a.AutoOpsEnabled || tick % 10 != 0) continue;

                // 2-a) 유휴 일꾼 자동 채집 투입 + 채집 정책 비율 점진 보정
                var wantType = GetDesiredGatherTypeForPlayer(p);
                bool rebalancedOne = false;
                for (int i = 0; i < _units.Count; i++)
                {
                    var u = _units[i];
                    if (u.OwnerId != p || u.Hp <= 0 || u.Kind != UnitKind.Worker) continue;
                    if (u.Order == UnitOrder.Idle)
                    {
                        var myBase = FindNearestBase(p, u.Xmm, u.Ymm, completedOnly: true) ?? FindBase(p);
                        AssignWorkerToBestResource(u, wantType, myBase != null ? myBase.Xmm : u.Xmm, myBase != null ? myBase.Ymm : u.Ymm);
                    }
                    else if (!rebalancedOne && u.Order == UnitOrder.Gather && u.CarryAmount == 0 && u.GatherWorkTicks == 0 && u.DesiredResourceType != wantType)
                    {
                        int aW = CountWorkersByResourceType(p, ResourceType.TypeA);
                        int bW = CountWorkersByResourceType(p, ResourceType.TypeB);
                        if ((wantType == ResourceType.TypeB && aW >= 2) || (wantType == ResourceType.TypeA && bW >= 1))
                        {
                            var myBase = FindNearestBase(p, u.Xmm, u.Ymm, completedOnly: true) ?? FindBase(p);
                            AssignWorkerToBestResource(u, wantType, myBase != null ? myBase.Xmm : u.Xmm, myBase != null ? myBase.Ymm : u.Ymm);
                            rebalancedOne = true;
                        }
                    }
                }

                // 2-b) 자원 비축 모드가 아닐 때 자동 생산 수행
                if (a.SaveMode || CountUnitsIncludingQueued(p) >= MaxUnitsPerPlayer) continue;

                if (a.AutoWorker)
                {
                    int bases = CountUnitsOfKind(p, UnitKind.Base, completedOnly: true);
                    int targetWorkers = Math.Min(MaxWorkersPerPlayer, Math.Max(6, bases * 9));
                    if (CountUnitsOfKindIncludingQueued(p, UnitKind.Worker) < targetWorkers && CanAfford(p, UnitKind.Worker))
                    {
                        TryAutoTrainOneFromIdleBuilding(p, UnitKind.Worker, UnitKind.Base);
                    }
                }

                // 전투 병종 비중별 자동 생산 (유휴 생산 건물 우선 채움)
                TryAutoTrainCombatByWeights(p, a);
            }
        }

        private void TryAutoTrainCombatByWeights(int playerId, PlayerAutoState a)
        {
            int wInf = a.InfantryWeight;
            int wRng = a.RangerWeight;
            int wHvy = a.HeavyWeight;
            if (wInf + wRng + wHvy <= 0) return;

            int cInf = CountUnitsOfKindIncludingQueued(playerId, UnitKind.Infantry);
            int cRng = CountUnitsOfKindIncludingQueued(playerId, UnitKind.Ranger);
            int cHvy = CountUnitsOfKindIncludingQueued(playerId, UnitKind.Heavy);

            // 현재 보유수 / 목표비중이 가장 낮은 활성 병종부터 우선 생산 (정수 교차곱 비교)
            UnitKind[] order = { UnitKind.Infantry, UnitKind.Ranger, UnitKind.Heavy };
            int[] weights = { wInf, wRng, wHvy };
            int[] counts = { cInf, cRng, cHvy };
            UnitKind[] bldgs = { UnitKind.Barracks, UnitKind.Range, UnitKind.Factory };

            for (int step = 0; step < 3; step++)
            {
                int bestIdx = -1;
                for (int k = 0; k < 3; k++)
                {
                    if (weights[k] <= 0) continue;
                    if (!HasIdleAutoProducer(playerId, bldgs[k])) continue;
                    if (!CanAfford(playerId, order[k])) continue;
                    if (bestIdx < 0 || counts[k] * weights[bestIdx] < counts[bestIdx] * weights[k])
                        bestIdx = k;
                }
                if (bestIdx < 0) break;
                if (TryAutoTrainOneFromIdleBuilding(playerId, order[bestIdx], bldgs[bestIdx]))
                    counts[bestIdx]++;
                else
                    break;
            }
        }

        private bool HasIdleAutoProducer(int playerId, UnitKind producerKind)
        {
            for (int i = 0; i < _units.Count; i++)
            {
                var u = _units[i];
                if (u.OwnerId == playerId && u.Hp > 0 && u.Kind == producerKind && !u.IsUnderConstruction && !u.AutoProductionDisabled && u.TrainQueue.Count == 0)
                    return true;
            }
            return false;
        }

        private bool TryAutoTrainOneFromIdleBuilding(int playerId, UnitKind unitKind, UnitKind producerKind)
        {
            if (CountUnitsIncludingQueued(playerId) >= MaxUnitsPerPlayer) return false;
            GetUnitCost(unitKind, out int costA, out int costB);
            if (!CanAfford(playerId, costA, costB)) return false;

            UnitState chosen = null;
            for (int i = 0; i < _units.Count; i++)
            {
                var u = _units[i];
                if (u.OwnerId != playerId || u.Hp <= 0 || u.Kind != producerKind || u.IsUnderConstruction || u.AutoProductionDisabled) continue;
                if (u.TrainQueue.Count > 0) continue;
                if (chosen == null || u.Id < chosen.Id) chosen = u;
            }
            if (chosen == null) return false;

            SpendResources(playerId, costA, costB);
            chosen.TrainQueue.Add(unitKind);
            chosen.TrainProgress = 0;
            chosen.TrainTotalTicks = GetUnitTrainTicks(unitKind, playerId);
            return true;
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

            // 규칙 6: 자동 기본 수입 없음 — 오직 일꾼 채집으로만 A/B 자원이 수급됩니다!

            // 1) 자원 독점 점유 무결성 검증 (사망·명령변경·고갈된 자원 잠금 즉시 해제)
            ValidateResourceOccupancy();

            // 1.5) 결정론적 연구 진행 & 플레이어 자동 채집·자동 생산 정책 평가
            UpdateResearchAndAutoOps(tick);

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

            // 2.5) 생산 건물 훈련 큐 진행 (같은 틱에 새로 스폰된 유닛이 즉시 행동 가능하도록 고정 순회)
            int preSpawnCount = _units.Count;
            for (int i = 0; i < preSpawnCount; i++)
            {
                var b = _units[i];
                if (b.Hp <= 0 || b.IsUnderConstruction || b.TrainQueue.Count == 0) continue;
                UpdateBuildingProduction(b);
            }

            // 3) 유닛·건물 행동 (독점 채집 / 최단완료 대기 / 반납 / 건설 / 하이브리드 이동 / 고지대 전투)
            for (int i = 0; i < _units.Count; i++)
            {
                var u = _units[i];
                if (u.Hp <= 0 || u.IsUnderConstruction) continue;
                if (u.Kind == UnitKind.Barracks || u.Kind == UnitKind.Range || u.Kind == UnitKind.Factory) continue;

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
                    bool arrived;
                    if (u.UseFlowField)
                    {
                        arrived = FollowFlowFieldOrDirect(u, tick);
                    }
                    else
                    {
                        if (u.PathIndex >= u.Path.Count && tick >= u.NextRepathTick && !HasClearLine(u.Xmm, u.Ymm, u.TargetXmm, u.TargetYmm, u.RadiusMm))
                        {
                            Terrain.FindPath(u.Xmm, u.Ymm, u.TargetXmm, u.TargetYmm, u.Path);
                            u.PathIndex = 0;
                            u.NextRepathTick = tick + 20;
                        }
                        arrived = FollowPathOrDirect(u, u.TargetXmm, u.TargetYmm, tick);
                    }
                    if (arrived)
                    {
                        u.Order = UnitOrder.Idle;
                        u.UseFlowField = false;
                        u.Path.Clear();
                        u.StuckTicks = 0;
                        u.ProgressTicks = 0;
                    }
                    continue;
                }

                if (u.AttackDamage <= 0) continue;
                bool isStaticDefense = (u.Kind == UnitKind.Base || u.Kind == UnitKind.Turret);
                if (isStaticDefense && u.AutoProductionDisabled) continue; // 포탑 사격 중지 토글

                bool isHold = u.Order == UnitOrder.HoldPosition;
                bool isPassive = !isStaticDefense && u.Stance == UnitStance.Passive;
                bool isDefensive = !isStaticDefense && u.Stance == UnitStance.Defensive;

                int scanRange = isStaticDefense
                    ? (u.AttackRangeMm + 1_800)
                    : (isHold || isDefensive
                        ? u.AttackRangeMm + 1_200
                        : (u.Kind == UnitKind.Worker ? 5_000 : Math.Max(u.AttackRangeMm + 6_500, 12_500)));
                var enemy = isPassive ? null : FindNearestEnemy(u, scanRange);
                if (enemy != null)
                {
                    if (IsInAttackRange(u, enemy))
                        TryAttack(u, enemy, tick);
                    else if (!isStaticDefense && !isHold && !isDefensive)
                        ChaseWithPathfinding(u, enemy.Xmm, enemy.Ymm, tick);
                }
                else if (u.Order == UnitOrder.AttackMove || u.Order == UnitOrder.Patrol)
                {
                    bool arrived;
                    if (u.UseFlowField)
                    {
                        arrived = FollowFlowFieldOrDirect(u, tick);
                    }
                    else
                    {
                        if (u.PathIndex >= u.Path.Count && tick >= u.NextRepathTick)
                        {
                            Terrain.FindPath(u.Xmm, u.Ymm, u.TargetXmm, u.TargetYmm, u.Path);
                            u.PathIndex = 0;
                            u.NextRepathTick = tick + 20;
                        }
                        arrived = FollowPathOrDirect(u, u.TargetXmm, u.TargetYmm, tick);
                    }
                    if (arrived)
                    {
                        if (u.Order == UnitOrder.Patrol)
                        {
                            int tmpX = u.TargetXmm, tmpY = u.TargetYmm;
                            u.TargetXmm = u.PatrolAnchorXmm;
                            u.TargetYmm = u.PatrolAnchorYmm;
                            u.PatrolAnchorXmm = tmpX;
                            u.PatrolAnchorYmm = tmpY;
                            Terrain.FindPath(u.Xmm, u.Ymm, u.TargetXmm, u.TargetYmm, u.Path);
                            u.PathIndex = 0;
                            u.NextRepathTick = tick + 15;
                        }
                        else
                        {
                            u.Order = UnitOrder.Idle;
                            u.UseFlowField = false;
                            u.Path.Clear();
                            u.StuckTicks = 0;
                            u.ProgressTicks = 0;
                        }
                    }
                }
            }

            // 4) 지형 준수 결정론적 유닛 분리
            ApplySeparation();

            // 5) 사망 유닛 정리 (건물 점유·자원 점유 해제 포함) & 최후 생존자 승패 판정 (멀티 본진 다수 허용!)
            for (int i = _units.Count - 1; i >= 0; i--)
            {
                if (_units[i].Hp <= 0)
                {
                    ReleaseWorkerResourceLock(_units[i]);
                    if (IsBuilding(_units[i].Kind))
                        Terrain.SetBuildingBlocked(_units[i].Xmm, _units[i].Ymm, _units[i].RadiusMm, false);
                    _units.RemoveAt(i);
                }
            }

            int aliveOwnerMask = 0;
            int aliveOwnerCount = 0;
            int lastAliveOwner = -1;
            for (int i = 0; i < _units.Count; i++)
            {
                var u = _units[i];
                if (u.Kind != UnitKind.Base || u.Hp <= 0) continue;
                int bit = 1 << u.OwnerId;
                if ((aliveOwnerMask & bit) == 0)
                {
                    aliveOwnerMask |= bit;
                    aliveOwnerCount++;
                    lastAliveOwner = u.OwnerId;
                }
            }

            if (aliveOwnerCount == 1) _winnerPlayerId = lastAliveOwner;
            else if (aliveOwnerCount == 0) _winnerPlayerId = -1;
        }

        private void UpdateWorkerGather(UnitState u, int tick)
        {
            if (u.CarryAmount > 0)
            {
                ReleaseWorkerResourceLock(u);
                u.IsWaitingForResource = false;
                u.Order = UnitOrder.ReturnResource;
                return;
            }

            var node = FindResourceNode(u.TargetResourceId);
            if (node == null || node.Remaining <= 0)
            {
                ReleaseWorkerResourceLock(u);
                u.IsWaitingForResource = false;
                var myBase = FindNearestBase(u.OwnerId, u.Xmm, u.Ymm, completedOnly: true) ?? FindBase(u.OwnerId);
                int refX = myBase != null ? myBase.Xmm : u.Xmm;
                int refY = myBase != null ? myBase.Ymm : u.Ymm;
                node = FindBestResourceNode(refX, refY, u.DesiredResourceType, 400_000, u.OwnerId, u.Id)
                    ?? FindBestResourceNode(refX, refY, null, 400_000, u.OwnerId, u.Id);
                if (node == null)
                {
                    u.Order = UnitOrder.Idle;
                    u.TargetResourceId = -1;
                    return;
                }
                u.TargetResourceId = node.Id;
                u.DesiredResourceType = node.Type;
                u.GatherWorkTicks = 0;
                u.StuckTicks = 0;
                Terrain.FindPath(u.Xmm, u.Ymm, node.Xmm, node.Ymm, u.Path);
                u.PathIndex = 0;
                u.NextRepathTick = tick + 20;
            }

            // ★ 규칙 1 & 2: 자원이 다른 유닛에 의해 점유 중이라면 → 같은 클러스터 내 빈 자원 우선, 없으면 채집이 가장 일찍 끝나는 자원 근처에서 대기!
            if (node.OccupiedByUnitId >= 0 && node.OccupiedByUnitId != u.Id)
            {
                int curRem = GetNodeRemainingWorkTicks(node);
                var alt = FindBestResourceNode(node.Xmm, node.Ymm, node.Type, 400_000, u.OwnerId, u.Id, clusterLimitMm: 28_000);
                if (alt != null && alt.Id != node.Id)
                {
                    bool altIsFree = alt.OccupiedByUnitId < 0 || alt.OccupiedByUnitId == u.Id;
                    int altRem = altIsFree ? 0 : GetNodeRemainingWorkTicks(alt);
                    // 빈 자원이 생겼거나, 다른 자원이 현재 대상보다 유의미하게(3틱 이상) 빨리 끝날 때만 전환해 왕복 진동 방지
                    if (altIsFree || altRem + 3 <= curRem)
                    {
                        node = alt;
                        u.TargetResourceId = node.Id;
                        u.GatherWorkTicks = 0;
                        u.IsWaitingForResource = false;
                        Terrain.FindPath(u.Xmm, u.Ymm, node.Xmm, node.Ymm, u.Path);
                        u.PathIndex = 0;
                        u.NextRepathTick = tick + 15;
                    }
                }

                // 여전히 점유 중인 자원(모든 인근 자원이 점유되어 가장 일찍 끝나는 자원이 선택된 경우) → 근처에서 대기!
                if (node.OccupiedByUnitId >= 0 && node.OccupiedByUnitId != u.Id)
                {
                    long wdx = node.Xmm - u.Xmm;
                    long wdy = node.Ymm - u.Ymm;
                    long waitReach = u.RadiusMm + 3_300;
                    if (wdx * wdx + wdy * wdy <= waitReach * waitReach)
                    {
                        u.IsWaitingForResource = true;
                        TurnTowards(u, wdx, wdy);
                        u.StuckTicks = 0;
                        u.ProgressTicks = 0;
                        u.ProgressAnchorXmm = u.Xmm;
                        u.ProgressAnchorYmm = u.Ymm;
                    }
                    else
                    {
                        u.IsWaitingForResource = false;
                        ChaseWithPathfinding(u, node.Xmm, node.Ymm, tick);
                    }
                    return;
                }
            }

            u.IsWaitingForResource = false;
            long dx = node.Xmm - u.Xmm;
            long dy = node.Ymm - u.Ymm;
            long reach = u.RadiusMm + 2_550;
            if (dx * dx + dy * dy <= reach * reach)
            {
                // 1자원 1유닛 독점 점유 획득!
                node.OccupiedByUnitId = u.Id;
                TurnTowards(u, dx, dy);
                u.StuckTicks = 0;
                u.ProgressTicks = 0;
                u.ProgressAnchorXmm = u.Xmm;
                u.ProgressAnchorYmm = u.Ymm;
                int gatherTotal = GetGatherDurationTicks(node.Type, u.OwnerId);
                u.GatherTotalTicks = gatherTotal;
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
                        ResourceType = node.Type,
                        SpawnTick = tick,
                    });
                }

                if (u.GatherWorkTicks >= gatherTotal)
                {
                    int yield = node.IsRich ? 30 : 20;
                    int taken = Math.Min(yield, node.Remaining);
                    node.Remaining -= taken;
                    node.OccupiedByUnitId = -1; // 채집 종료 즉시 점유 해제 → 대기 일꾼 즉시 진입 가능!
                    u.CarryAmount = taken;
                    u.CarryType = node.Type;
                    u.GatherWorkTicks = 0;
                    u.GatherTotalTicks = 0;
                    u.Order = UnitOrder.ReturnResource;
                    u.StuckTicks = 0;

                    var dropBase = FindNearestBase(u.OwnerId, u.Xmm, u.Ymm, completedOnly: true) ?? FindBase(u.OwnerId);
                    if (dropBase != null)
                    {
                        Terrain.FindPath(u.Xmm, u.Ymm, dropBase.Xmm, dropBase.Ymm, u.Path);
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
            u.IsWaitingForResource = false;
            var myBase = FindNearestBase(u.OwnerId, u.Xmm, u.Ymm, completedOnly: true) ?? FindBase(u.OwnerId);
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
                    if (u.CarryType == ResourceType.TypeB)
                        _resourceB[u.OwnerId] = GetResourceB(u.OwnerId) + u.CarryAmount;
                    else
                        _resourceA[u.OwnerId] = GetResourceA(u.OwnerId) + u.CarryAmount;
                    u.CarryAmount = 0;
                }

                u.Order = UnitOrder.Gather;
                var prevNode = FindResourceNode(u.TargetResourceId);
                ResourceNode nextNode = null;
                if (prevNode != null && prevNode.Remaining > 0 && (prevNode.OccupiedByUnitId < 0 || prevNode.OccupiedByUnitId == u.Id))
                    nextNode = prevNode;
                else
                    nextNode = FindBestResourceNode(myBase.Xmm, myBase.Ymm, u.DesiredResourceType, 400_000, u.OwnerId, u.Id)
                            ?? FindBestResourceNode(myBase.Xmm, myBase.Ymm, null, 400_000, u.OwnerId, u.Id);

                if (nextNode != null)
                {
                    u.TargetResourceId = nextNode.Id;
                    u.DesiredResourceType = nextNode.Type;
                    Terrain.FindPath(u.Xmm, u.Ymm, nextNode.Xmm, nextNode.Ymm, u.Path);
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
            u.IsWaitingForResource = false;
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
                        ResourceType = ResourceType.TypeA,
                        SpawnTick = tick,
                    });
                }

                if (bldg.BuildProgress >= bldg.BuildTotalTicks)
                {
                    bldg.IsUnderConstruction = false;
                    bldg.BuildProgress = bldg.BuildTotalTicks;
                    bldg.Hp = Math.Min(bldg.MaxHp, bldg.Hp + bldg.MaxHp / 5);
                    AssignWorkerToBestResource(u, u.DesiredResourceType, bldg.Xmm, bldg.Ymm);
                }
            }
            else
            {
                ChaseWithPathfinding(u, bldg.Xmm, bldg.Ymm, tick);
            }
        }

        /// <summary>
        /// 하이브리드 Flow Field 주행:
        /// - 목적지 5.5m 이내 근접 시 개별 포메이션 좌표로 정밀 착지
        /// - 그 외 전역 구간은 공유 Flow Field에서 O(1) 방향 조회 + 무비용 동일방향 2스텝 선행 조향으로 고속 이동
        /// - 목표 타일(DirGoal) 도달 또는 목표 반경 내 혼잡 시 깔끔히 도착 완료
        /// - 건물 경계 등 DirNone 타일에 임시로 놓이면 국소 A*로 안전 탈출
        /// </summary>
        private bool FollowFlowFieldOrDirect(UnitState u, int tick)
        {
            long fdx = u.TargetXmm - u.Xmm;
            long fdy = u.TargetYmm - u.Ymm;
            long fd2 = fdx * fdx + fdy * fdy;

            var ff = FlowFields.GetOrBuild(u.FlowGoalX, u.FlowGoalY, tick);
            long gdx = (ff.GoalX * TerrainMap.TileSizeMm + 500) - u.Xmm;
            long gdy = (ff.GoalY * TerrainMap.TileSizeMm + 500) - u.Ymm;
            long gd2 = gdx * gdx + gdy * gdy;

            // 개별 포메이션 도착 지점 5.5m 이내면 직선 정밀 착지
            if (fd2 <= 5_500L * 5_500L && u.StuckTicks < 4 && HasClearLine(u.Xmm, u.Ymm, u.TargetXmm, u.TargetYmm, u.RadiusMm))
            {
                if (MoveStepWithTerrain(u, u.TargetXmm, u.TargetYmm, tick))
                    return true;
                if ((u.StuckTicks >= 12 || u.ProgressTicks >= 20) && (fd2 <= 4_500L * 4_500L || gd2 <= 7_500L * 7_500L))
                    return true;
                return false;
            }

            int curTx = Clamp(u.Xmm / TerrainMap.TileSizeMm, 0, TerrainMap.Width - 1);
            int curTy = Clamp(u.Ymm / TerrainMap.TileSizeMm, 0, TerrainMap.Height - 1);
            byte dir = ff.GetDirection(curTx, curTy);

            if (dir == FlowFieldSlot.DirGoal)
            {
                if (MoveStepWithTerrain(u, u.TargetXmm, u.TargetYmm, tick))
                    return true;
                // 이미 공유 목적지 타일에 도달했으므로 포메이션 지점이 막혔거나 붐비면 즉시 도착 완료
                if (u.StuckTicks >= 8 || u.ProgressTicks >= 16)
                    return true;
                return false;
            }

            if (dir < 8)
            {
                // 1) 타일 중심 흡인을 제거한 2x2 정수 이중선형 보간 Flow 벡터 + 전방 아군 추월/측면 회피 조향!
                int steerX, steerY;
                if (u.StuckTicks < 2 && ff.SampleBlendedVector(Terrain, u.Xmm, u.Ymm, out int fvx, out int fvy))
                {
                    ApplyLocalAvoidanceToFlow(u, fvx, fvy, out int finalVx, out int finalVy);
                    steerX = Clamp(u.Xmm + finalVx * 2, 600, MapWidthMm - 600);
                    steerY = Clamp(u.Ymm + finalVy * 2, 600, MapHeightMm - 600);
                }
                else
                {
                    // 경사로 모서리·건물 틈 등 막힘 시 정확한 다음 타일 중심으로 안전 통과
                    int nx = curTx + TerrainMap.DirX[dir];
                    int ny = curTy + TerrainMap.DirY[dir];
                    steerX = nx * TerrainMap.TileSizeMm + 500;
                    steerY = ny * TerrainMap.TileSizeMm + 500;
                }

                MoveStepWithTerrain(u, steerX, steerY, tick);
                if ((u.StuckTicks >= 16 || u.ProgressTicks >= 28) && (fd2 <= 6_500L * 6_500L || gd2 <= 8_500L * 8_500L))
                    return true;
                return false;
            }

            // DirNone (예: 건물 점유 경계 타일에 임시 겹침): A* 국소 탈출 폴백
            ChaseWithPathfinding(u, u.TargetXmm, u.TargetYmm, tick);
            if ((u.StuckTicks >= 16 || u.ProgressTicks >= 28) && (fd2 <= 6_500L * 6_500L || gd2 <= 8_500L * 8_500L))
                return true;
            return false;
        }

        /// <summary>
        /// 100% 정수 결정론 로컬 회피/추월 조향 (Boids 분리 + 전방 저속/대형 유닛 측면 추월):
        /// 빠른 소형 유닛(보병/원거리)이 느린 대형 유닛(전차)이나 선행 아군과 1열로 겹치지 않고 자연스럽게 횡대로 펼쳐져 행군합니다.
        /// </summary>
        private void ApplyLocalAvoidanceToFlow(UnitState u, int flowVx, int flowVy, out int outVx, out int outVy)
        {
            long sepX = 0, sepY = 0;
            long overtakeX = 0, overtakeY = 0;

            int myR = u.RadiusMm;
            // 수직(우측) 벡터 (-flowVy, flowVx)
            int perpX = -flowVy;
            int perpY = flowVx;

            for (int i = 0; i < _units.Count; i++)
            {
                var other = _units[i];
                if (other.Id == u.Id || other.Hp <= 0 || IsBuilding(other.Kind)) continue;
                if (IsWorkerIgnoringUnitCollision(other)) continue;

                long dx = u.Xmm - other.Xmm; // other → u
                long dy = u.Ymm - other.Ymm;
                int lookAhead = myR + other.RadiusMm + 2_400;
                if (Math.Abs(dx) > lookAhead || Math.Abs(dy) > lookAhead) continue;

                long d2 = dx * dx + dy * dy;
                if (d2 >= (long)lookAhead * lookAhead) continue;

                int d = d2 == 0 ? 1 : IntSqrt(d2);
                int minSpace = myR + other.RadiusMm + 850;

                // 1) 근접 아군/유닛 반발 조향 (겹침 사전 방지 — 횡대 간격 유지)
                if (d < minSpace)
                {
                    int strength = (minSpace - d) * 900 / minSpace;
                    if (d2 == 0)
                    {
                        int side = u.FormationLane != 0 ? (u.FormationLane > 0 ? 1 : -1) : (((u.Id & 1) == 0) ? 1 : -1);
                        sepX += (long)perpX * side * strength / 1000;
                        sepY += (long)perpY * side * strength / 1000;
                    }
                    else
                    {
                        sepX += dx * strength / d;
                        sepY += dy * strength / d;
                    }
                }

                // 2) 전방 아군/저속 대형 유닛 측면 추월 조향 (앞을 막고 있으면 좌/우 접선으로 비켜 추월!)
                long toOtherX = -dx;
                long toOtherY = -dy;
                long fwdDot = toOtherX * flowVx + toOtherY * flowVy;
                if (fwdDot > 0)
                {
                    bool otherSlowerOrIdle = other.SpeedPerTickMm < u.SpeedPerTickMm || other.Order == UnitOrder.Idle || other.RadiusMm > myR;
                    int overtakeDist = otherSlowerOrIdle ? lookAhead : (minSpace + 700);
                    if (d < overtakeDist)
                    {
                        long cross = toOtherX * flowVy - toOtherY * flowVx;
                        int side;
                        if (cross > 180_000) side = -1;
                        else if (cross < -180_000) side = 1;
                        else side = u.FormationLane != 0 ? (u.FormationLane > 0 ? 1 : -1) : (((u.Id & 1) == 0) ? 1 : -1);

                        int weight = (overtakeDist - d) * (otherSlowerOrIdle ? 750 : 480) / overtakeDist;
                        overtakeX += (long)perpX * side * weight / 1000;
                        overtakeY += (long)perpY * side * weight / 1000;
                    }
                }
            }

            int ax = Clamp((int)(sepX + overtakeX), -820, 820);
            int ay = Clamp((int)(sepY + overtakeY), -820, 820);
            outVx = flowVx + ax;
            outVy = flowVy + ay;

            if ((long)outVx * flowVx + (long)outVy * flowVy < 120_000)
            {
                int side = u.FormationLane != 0 ? (u.FormationLane > 0 ? 1 : -1) : (((u.Id & 1) == 0) ? 1 : -1);
                outVx = flowVx * 6 / 10 + perpX * side * 6 / 10;
                outVy = flowVy * 6 / 10 + perpY * side * 6 / 10;
            }
        }

        private void ChaseWithPathfinding(UnitState u, int targetXmm, int targetYmm, int tick)
        {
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

            bool moved = TryCommitStep(u, u.Xmm + vx, u.Ymm + vy);
            if (!moved)
            {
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
                    u.Path.Clear();
                    u.PathIndex = 0;
                    u.NextRepathTick = 0;
                }
                else if (u.ProgressTicks >= 48)
                {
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
                    u.ProgressTicks = 16;
                }
            }
            return false;
        }

        private bool HasClearLine(int x0, int y0, int x1, int y1, int moverRadiusMm = 0)
        {
            int dx = x1 - x0;
            int dy = y1 - y0;
            int steps = Math.Max(Math.Abs(dx), Math.Abs(dy)) / 600;
            if (steps <= 1) return Terrain.CanStepBetweenMm(x0, y0, x1, y1);
            if (steps > 24) return false;

            int prevTx = Clamp(x0 / TerrainMap.TileSizeMm, 0, TerrainMap.Width - 1);
            int prevTy = Clamp(y0 / TerrainMap.TileSizeMm, 0, TerrainMap.Height - 1);

            for (int i = 1; i <= steps; i++)
            {
                int px = x0 + dx * i / steps;
                int py = y0 + dy * i / steps;
                if (!Terrain.IsPassableAtMm(px, py)) return false;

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
            if (a.HeightLevel > b.HeightLevel)
                r += 1_800;
            return dx * dx + dy * dy <= r * r;
        }

        private void TryAttack(UnitState attacker, UnitState target, int tick)
        {
            TurnTowards(attacker, (long)target.Xmm - attacker.Xmm, (long)target.Ymm - attacker.Ymm);
            attacker.ProgressTicks = 0;
            attacker.ProgressAnchorXmm = attacker.Xmm;
            attacker.ProgressAnchorYmm = attacker.Ymm;

            if (attacker.CooldownLeft > 0) return;
            attacker.CooldownLeft = attacker.AttackCooldownTicks;

            int variance = _rng.Range(-2, 3);
            int dmg = Math.Max(1, attacker.AttackDamage + variance);

            if (attacker.OwnerId >= 1 && attacker.OwnerId <= 4)
            {
                int wLv = _playerAuto[attacker.OwnerId].WeaponLv;
                if (wLv > 0) dmg = dmg * (100 + wLv * 15) / 100;
            }
            if (target.OwnerId >= 1 && target.OwnerId <= 4)
            {
                int aLv = _playerAuto[target.OwnerId].ArmorLv;
                if (aLv > 0) dmg = Math.Max(1, dmg * (100 - aLv * 12) / 100);
            }

            bool highGround = attacker.HeightLevel > target.HeightLevel;
            if (highGround)
                dmg = dmg * 130 / 100;
            else if (attacker.HeightLevel < target.HeightLevel)
                dmg = Math.Max(1, dmg * 75 / 100);

            target.Hp = Math.Max(0, target.Hp - dmg);
            // 규칙 6: 처치 보상 자원 없음 (오직 채집으로만 자원 수급)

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

                    if (!aBldg && !bBldg && (aNoCol || IsWorkerIgnoringUnitCollision(b)))
                        continue;

                    if (!aBldg && !bBldg && !IsEnemy(a.OwnerId, b.OwnerId) && (a.ProgressTicks >= 22 || b.ProgressTicks >= 22))
                        continue;

                    int minDist = a.RadiusMm + b.RadiusMm;
                    int maxPush = 190;
                    // 이동 중인 아군끼리도 1열 겹침 방지를 위해 96% 반경과 충분한 분리력 유지
                    if (!aBldg && !bBldg && !IsEnemy(a.OwnerId, b.OwnerId) && a.Order != UnitOrder.Idle && b.Order != UnitOrder.Idle)
                    {
                        minDist = minDist * 96 / 100;
                        maxPush = 155;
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
            hash ^= unchecked((uint)(GatherSpeedPercent * 31 + ProductionSpeedPercent * 17) * SimulationConst.HashPrime1);
            for (int p = 1; p <= 4; p++)
            {
                hash ^= unchecked((uint)GetResourceA(p) * (p % 2 == 0 ? SimulationConst.HashPrime1 : SimulationConst.HashPrime3));
                hash ^= unchecked((uint)GetResourceB(p) * (p % 2 == 0 ? SimulationConst.HashPrime2 : SimulationConst.HashPrime1));
                var a = _playerAuto[p];
                uint aMix = unchecked((uint)(
                    (a.AutoOpsEnabled ? 1 : 0) + ((int)a.GatherPolicy << 1) + (a.SaveMode ? 16 : 0) +
                    (a.AutoWorker ? 32 : 0) + (a.AutoJoin ? 64 : 0) + (a.InfantryWeight << 7) +
                    (a.RangerWeight << 9) + (a.HeavyWeight << 11) + (a.WeaponLv << 13) +
                    (a.ArmorLv << 15) + (a.GatherLv << 17) + (a.ProdLv << 19) +
                    ((a.ActiveResearchKind + 2) << 21) + (a.ResearchProgress * 7) + (a.ResearchQueue.Count * 31) +
                    (a.HasRally ? (a.RallyXmm * 3 + a.RallyYmm * 5) : 0)));
                hash ^= unchecked(aMix * SimulationConst.HashPrime3);
            }

            for (int i = 0; i < _resourceNodes.Count; i++)
            {
                var rn = _resourceNodes[i];
                hash ^= unchecked((uint)(rn.Id * 37 + rn.Remaining * 3 + (int)rn.Type * 13 + rn.OccupiedByUnitId * 7) * SimulationConst.HashPrime2);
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
                hash ^= unchecked((uint)(u.CarryAmount * 53 + (int)u.CarryType * 7 + (int)u.DesiredResourceType * 11 + (u.IsWaitingForResource ? 29 : 0) + u.GatherWorkTicks * 17 + u.BuildProgress * 19 + (u.IsUnderConstruction ? 1 : 0)) * SimulationConst.HashPrime3);
                hash ^= unchecked((uint)(u.TrainProgress * 23 + u.TrainTotalTicks * 13 + u.TrainQueue.Count * 41) * SimulationConst.HashPrime2);
                for (int q = 0; q < u.TrainQueue.Count; q++)
                    hash ^= unchecked((uint)((int)u.TrainQueue[q] + 1) * (uint)(q + 3) * SimulationConst.HashPrime3);
                hash ^= unchecked((uint)((int)u.Order * 31 + (u.InShallowWater ? 1 : 0) + u.HeightLevel * 7 + (u.UseFlowField ? 127 : 0) + u.FlowGoalX * 13 + u.FlowGoalY * 29 + (u.FormationLane + 4) * 5 + ((int)u.Stance * 43) + (u.AutoProductionDisabled ? 89 : 0)) * SimulationConst.HashPrime1);
                hash = (hash << 5) | (hash >> 27);
            }
            return hash;
        }

        public string DescribeState()
        {
            return $"winner={_winnerPlayerId} resA=[{GetResourceA(1)},{GetResourceA(2)},{GetResourceA(3)},{GetResourceA(4)}] resB=[{GetResourceB(1)},{GetResourceB(2)},{GetResourceB(3)},{GetResourceB(4)}] units={_units.Count}";
        }

        public void WriteSnapshot(SnapshotWriter w)
        {
            w.Int(nameof(ActivePlayerCount), ActivePlayerCount);
            w.Int(nameof(GatherSpeedPercent), GatherSpeedPercent);
            w.Int(nameof(ProductionSpeedPercent), ProductionSpeedPercent);
            w.Int(nameof(_nextUnitId), _nextUnitId);
            w.Int(nameof(_nextResourceId), _nextResourceId);
            w.Int(nameof(_trainSpawnCursor), _trainSpawnCursor);
            w.Int(nameof(_winnerPlayerId), _winnerPlayerId);
            w.DictIntInt(nameof(_resourceA), _resourceA);
            w.DictIntInt(nameof(_resourceB), _resourceB);

            for (int p = 1; p <= 4; p++)
            {
                var a = _playerAuto[p];
                w.Bool("AEn", a.AutoOpsEnabled);
                w.Int("AGp", (int)a.GatherPolicy);
                w.Bool("ASv", a.SaveMode);
                w.Bool("AWk", a.AutoWorker);
                w.Bool("AJn", a.AutoJoin);
                w.Int("AInf", a.InfantryWeight);
                w.Int("ARng", a.RangerWeight);
                w.Int("AHvy", a.HeavyWeight);
                w.Bool("ARal", a.HasRally);
                w.Int("ARx", a.RallyXmm);
                w.Int("ARy", a.RallyYmm);
                w.Int("AWlv", a.WeaponLv);
                w.Int("AAlv", a.ArmorLv);
                w.Int("AGlv", a.GatherLv);
                w.Int("APlv", a.ProdLv);
                w.Int("ARk", a.ActiveResearchKind);
                w.Int("ARp", a.ResearchProgress);
                w.Int("ARt", a.ResearchTotalTicks);
                w.Int("ARqC", a.ResearchQueue.Count);
                for (int q = 0; q < a.ResearchQueue.Count; q++) w.Int("ARqI", a.ResearchQueue[q]);
            }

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
                w.Int("NType", (int)rn.Type);
                w.Int("NOcc", rn.OccupiedByUnitId);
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
                w.Int("PX", u.PatrolAnchorXmm);
                w.Int("PY", u.PatrolAnchorYmm);
                w.Int("Tgt", u.TargetUnitId);
                w.Int("Stance", (int)u.Stance);
                w.Bool("AutoDis", u.AutoProductionDisabled);
                w.Int("Carry", u.CarryAmount);
                w.Int("CarryType", (int)u.CarryType);
                w.Int("DesiredType", (int)u.DesiredResourceType);
                w.Int("TgtRes", u.TargetResourceId);
                w.Int("GatherT", u.GatherWorkTicks);
                w.Int("GatherTot", u.GatherTotalTicks);
                w.Bool("WaitRes", u.IsWaitingForResource);
                w.Bool("UnderBuild", u.IsUnderConstruction);
                w.Int("BuildProg", u.BuildProgress);
                w.Int("BuildTot", u.BuildTotalTicks);
                w.Int("TrainProg", u.TrainProgress);
                w.Int("TrainTot", u.TrainTotalTicks);
                w.Int("TrainQCount", u.TrainQueue.Count);
                for (int q = 0; q < u.TrainQueue.Count; q++)
                    w.Int("TrainQItem", (int)u.TrainQueue[q]);
                w.Bool("Shallow", u.InShallowWater);
                w.Int("Height", u.HeightLevel);
                w.Bool("UseFF", u.UseFlowField);
                w.Int("FFX", u.FlowGoalX);
                w.Int("FFY", u.FlowGoalY);
                w.Int("Lane", u.FormationLane);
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
            GatherSpeedPercent = r.Int();
            ProductionSpeedPercent = r.Int();
            _nextUnitId = r.Int();
            _nextResourceId = r.Int();
            _trainSpawnCursor = r.Int();
            _winnerPlayerId = r.Int();
            r.DictIntIntInto(_resourceA);
            r.DictIntIntInto(_resourceB);

            for (int p = 1; p <= 4; p++)
            {
                var a = _playerAuto[p];
                a.AutoOpsEnabled = r.Bool();
                a.GatherPolicy = (AutoGatherPolicy)r.Int();
                a.SaveMode = r.Bool();
                a.AutoWorker = r.Bool();
                a.AutoJoin = r.Bool();
                a.InfantryWeight = r.Int();
                a.RangerWeight = r.Int();
                a.HeavyWeight = r.Int();
                a.HasRally = r.Bool();
                a.RallyXmm = r.Int();
                a.RallyYmm = r.Int();
                a.WeaponLv = r.Int();
                a.ArmorLv = r.Int();
                a.GatherLv = r.Int();
                a.ProdLv = r.Int();
                a.ActiveResearchKind = r.Int();
                a.ResearchProgress = r.Int();
                a.ResearchTotalTicks = r.Int();
                int rq = r.Int();
                a.ResearchQueue.Clear();
                for (int q = 0; q < rq; q++) a.ResearchQueue.Add(r.Int());
            }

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
                    Type = (ResourceType)r.Int(),
                    OccupiedByUnitId = r.Int(),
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
                u.PatrolAnchorXmm = r.Int();
                u.PatrolAnchorYmm = r.Int();
                u.TargetUnitId = r.Int();
                u.Stance = (UnitStance)r.Int();
                u.AutoProductionDisabled = r.Bool();
                u.CarryAmount = r.Int();
                u.CarryType = (ResourceType)r.Int();
                u.DesiredResourceType = (ResourceType)r.Int();
                u.TargetResourceId = r.Int();
                u.GatherWorkTicks = r.Int();
                u.GatherTotalTicks = r.Int();
                u.IsWaitingForResource = r.Bool();
                u.IsUnderConstruction = r.Bool();
                u.BuildProgress = r.Int();
                u.BuildTotalTicks = r.Int();
                u.TrainProgress = r.Int();
                u.TrainTotalTicks = r.Int();
                int qCount = r.Int();
                u.TrainQueue.Clear();
                for (int q = 0; q < qCount; q++)
                    u.TrainQueue.Add((UnitKind)r.Int());
                u.InShallowWater = r.Bool();
                u.HeightLevel = r.Int();
                u.UseFlowField = r.Bool();
                u.FlowGoalX = r.Int();
                u.FlowGoalY = r.Int();
                u.FormationLane = (sbyte)r.Int();
                r.ListVec2IInto(u.Path);
                u.PathIndex = r.Int();
                u.NextRepathTick = r.Int();
                u.StuckTicks = r.Int();
                u.ProgressAnchorXmm = r.Int();
                u.ProgressAnchorYmm = r.Int();
                u.ProgressTicks = r.Int();
            }
            FlowFields.Clear(resetStats: false);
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

        private static readonly int[] AtanLutDeciDeg =
        {
            0, 36, 71, 106, 140, 174, 206, 236, 266, 294, 320, 345, 369, 391, 412, 432, 450
        };

        private static int IntAtan2Deg(long dx, long dz)
        {
            if (dx == 0 && dz == 0) return 0;
            long ax = dx < 0 ? -dx : dx;
            long az = dz < 0 ? -dz : dz;

            int octantDeg = ax <= az ? AtanRatioDeg(ax, az) : 90 - AtanRatioDeg(az, ax);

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

    public sealed class PlaytestHoldPositionHandler : CommandHandlerBase<HoldPositionCommand>
    {
        private readonly PlaytestRtsSystem _sys;
        public override CommandType TargetType => CommandType.HoldPosition;
        public PlaytestHoldPositionHandler(PlaytestRtsSystem sys) => _sys = sys;
        protected override void ExecuteTyped(HoldPositionCommand c, int tick) => _sys.IssueHoldPosition(c.PlayerId, c.UnitIds);
    }

    public sealed class PlaytestPatrolHandler : CommandHandlerBase<PatrolCommand>
    {
        private readonly PlaytestRtsSystem _sys;
        public override CommandType TargetType => CommandType.Patrol;
        public PlaytestPatrolHandler(PlaytestRtsSystem sys) => _sys = sys;
        protected override void ExecuteTyped(PatrolCommand c, int tick) => _sys.IssuePatrol(c.PlayerId, c.UnitIds, c.TargetX, c.TargetZ);
    }

    public sealed class PlaytestSetRallyHandler : CommandHandlerBase<SetRallyCommand>
    {
        private readonly PlaytestRtsSystem _sys;
        public override CommandType TargetType => CommandType.SetRally;
        public PlaytestSetRallyHandler(PlaytestRtsSystem sys) => _sys = sys;
        protected override void ExecuteTyped(SetRallyCommand c, int tick) => _sys.IssueSetRally(c.PlayerId, c.TargetX, c.TargetZ);
    }

    public sealed class PlaytestCancelBuildHandler : CommandHandlerBase<CancelBuildCommand>
    {
        private readonly PlaytestRtsSystem _sys;
        public override CommandType TargetType => CommandType.CancelBuild;
        public PlaytestCancelBuildHandler(PlaytestRtsSystem sys) => _sys = sys;
        protected override void ExecuteTyped(CancelBuildCommand c, int tick) => _sys.IssueCancelOrDestroyBuilding(c.PlayerId, c.BuildingId);
    }

    public sealed class PlaytestDestroyBuildingHandler : CommandHandlerBase<DestroyBuildingCommand>
    {
        private readonly PlaytestRtsSystem _sys;
        public override CommandType TargetType => CommandType.DestroyBuilding;
        public PlaytestDestroyBuildingHandler(PlaytestRtsSystem sys) => _sys = sys;
        protected override void ExecuteTyped(DestroyBuildingCommand c, int tick) => _sys.IssueCancelOrDestroyBuilding(c.PlayerId, c.BuildingId);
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
                _sys.IssueConstructAssist(c.PlayerId, c.UnitIds, BitConverter.ToInt32(c.Payload, 0));
            else if (c.SubType == 3 && c.Payload != null && c.Payload.Length >= 1)
                _sys.IssueFormationOrRetreat(c.PlayerId, c.UnitIds, c.Payload[0]);
            else if (c.SubType == 4 && c.Payload != null && c.Payload.Length >= 4)
                _sys.IssueCancelOrDestroyBuilding(c.PlayerId, BitConverter.ToInt32(c.Payload, 0));
            else if (c.SubType == 5 && c.Payload != null && c.Payload.Length >= 4)
                _sys.IssueRepairBuilding(c.PlayerId, BitConverter.ToInt32(c.Payload, 0));
            else if (c.SubType == 6 && c.Payload != null && c.Payload.Length >= 4)
                _sys.IssueAutoConstructAssist(c.PlayerId, BitConverter.ToInt32(c.Payload, 0));
            else if (c.SubType == 7 && c.Payload != null && c.Payload.Length >= 8)
                _sys.IssueSetAutoPolicy(c.PlayerId, c.Payload);
            else if (c.SubType == 8 && c.Payload != null && c.Payload.Length >= 2)
                _sys.IssueResearchAction(c.PlayerId, c.Payload);
            else if (c.SubType == 9 && c.Payload != null && c.Payload.Length >= 1)
                _sys.IssueSetStance(c.PlayerId, c.UnitIds, (UnitStance)c.Payload[0]);
            else if (c.SubType == 10 && c.Payload != null && c.Payload.Length >= 4)
                _sys.IssueToggleBuildingAutoProd(c.PlayerId, BitConverter.ToInt32(c.Payload, 0));
            else if (c.SubType == 11 && c.Payload != null && c.Payload.Length >= 4)
                _sys.IssueTrainAtBuilding(c.PlayerId, BitConverter.ToInt32(c.Payload, 0));
        }
    }
}
