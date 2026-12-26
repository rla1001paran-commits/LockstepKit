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
        TypeA = 0, // 미네랄 (Minerals)
        TypeB = 1, // 베스핀 가스 (Vespene Gas)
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
        Weapon = 0,          // 무기 업그레이드 (Lv1~3, 유닛별 원작 계수 +1~+5)
        Armor = 1,           // 장갑·쉴드 업그레이드 (Lv1~3, 고정 방어 +1~+2)
        GatherSpeed = 2,     // 채집 속도 (+18%/Lv)
        ProductionSpeed = 3, // 생산 속도 (+18%/Lv)
    }

    /// <summary>
    /// 256x256 8인 FFA '더 헌터(The Hunters)' 스타크래프트 풀기믹 결정론적 RTS 시뮬레이션 시스템 (<see cref="ISimSystem"/>).
    /// - 3종족(테란·프로토스·저그) 23종 전투 유닛 + 3종 일꾼 + 5종 건물 + 마인·인터셉터·투사체·스톰/플레이그
    /// - 100% 정수 결정론 · 스냅샷 · 해시 · UI v4.0 동적 N각형 자동 조합/채집/예약건설 호환
    /// </summary>
    public sealed partial class PlaytestRtsSystem : ISimSystem
    {
        public const int MaxPlayers = StarCraftSpecs.MaxPlayers; // 8인 FFA
        public const int MapWidthMm = TerrainMap.Width * TerrainMap.TileSizeMm;
        public const int MapHeightMm = TerrainMap.Height * TerrainMap.TileSizeMm;
        public const int StartResourceA = 50;
        public const int StartResourceB = 0;
        public const int HealCostA = 40;
        public const int HealCostB = 0;
        public const int HealAmount = 35;
        public const int GatherDurationTypeATicks = 56; // 미네랄 2.8초 채집 (+왕복 ≈ 5.0초 / 8M, 스타 브루드워 Fastest 기준)
        public const int GatherDurationTypeBTicks = 46; // 가스 2.3초 채집 (+왕복 ≈ 4.5초 / 8G, 일꾼 3기 포화)
        public const int GatherDurationTicks = GatherDurationTypeATicks;
        public const int MaxTrainQueue = 5;
        public const int MaxUnitsPerPlayer = 90;
        public const int MaxWorkersPerPlayer = 26;

        public int GatherSpeedPercent { get; set; } = 100;
        public int ProductionSpeedPercent { get; set; } = 100;

        /// <summary>활성 플레이어 수 (2, 4, 또는 8 = 헌터 8인 FFA).</summary>
        public int ActivePlayerCount { get; set; } = 8;

        /// <summary>선택된 맵 종류 (헌터 8P / 협곡 전초기지 / 십자 고지 전장).</summary>
        public MapKind SelectedMap { get; set; } = MapKind.Hunters8P;

        /// <summary>플레이어별 팀 설정 (0=개인전 FFA, 1=1팀, 2=2팀).</summary>
        public int[] ConfiguredTeams { get; } = new int[MaxPlayers + 1];

        /// <summary>플레이어별 종족 설정 (인덱스 1..8). ResetForSimulation 전에 설정 가능.</summary>
        public RaceKind[] ConfiguredRaces { get; } =
        {
            RaceKind.Terran, // 0 unused
            RaceKind.Terran, RaceKind.Protoss, RaceKind.Zerg, RaceKind.Terran,
            RaceKind.Protoss, RaceKind.Zerg, RaceKind.Terran, RaceKind.Protoss,
        };

        /// <summary>
        /// 시뮬레이션 내장 결정론 AI 비트마스크 (bit p = playerId p).
        /// 로컬 8인 FFA에서 P1/P2는 락스텝 2클라로 구동하고 P3..P8은 내장 결정론 AI로 돌려 2클라 해시 100% 일치 + 고성능 보장!
        /// </summary>
        public int SimAiPlayerMask { get; set; } = 0;
        /// <summary>타이틀 디오라마·컷신 등 기지 없이 유닛 연출만 구동할 때 승패 판정을 비활성화합니다.</summary>
        public bool DisableVictoryCheck { get; set; }

#if DEBUG
        internal Balancing.MatchTelemetryCollector DebugTelemetry { get; set; }
#endif

        /// <summary>타이틀 3D 디오라마 전용: 기본 스폰된 기지·자원을 비우고 영웅 유닛만 배치할 때 사용합니다.</summary>
        public void ClearEntitiesForShowcase()
        {
            _units.Clear();
            _resourceNodes.Clear();
        }

        public readonly struct ExpansionSite
        {
            public readonly int Xmm;
            public readonly int Ymm;
            public readonly bool IsMain;
            public readonly bool IsRich;

            public ExpansionSite(int xMm, int yMm, bool isMain, bool isRich)
            {
                Xmm = xMm; Ymm = yMm; IsMain = isMain; IsRich = isRich;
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
            public int VelXmm;
            public int VelYmm;
            public bool ThrustedThisTick;
            public int RadiusMm;
            public int Hp;
            public int MaxHp;
            public int Shield;
            public int MaxShield;
            public int ShieldRegenDelayTicks;
            public int Energy;     // x10 스케일 (2000 = 200)
            public int MaxEnergy;
            public int Armor;
            public int SpeedPerTickMm;
            public int AttackRangeMm;
            public int AttackDamage;
            public int AttackCooldownTicks;
            public int CooldownLeft;
            public int FacingDeg;
            public int PrevFacingDeg;
            public int TurnRateDegPerTick;

            // 스타크래프트 기믹 상태 (모두 해시·스냅샷 포함!)
            public bool IsFlying;
            public bool IsSieged;
            public bool IsBurrowed;
            public int MorphTicksLeft;
            public int StimTicksLeft;
            public int MinesLeft;
            public int MinePlaceCooldown;
            public int ParentUnitId = -1;  // 인터셉터 → 캐리어 ID
            public int CarrierSpawnTimer;  // 캐리어 인터셉터 자동 보충 타이머
            public int PlagueTicksLeft;    // 디파일러 플레이그 지속 틱
            public int RegenAccum;         // 저그 HP 자동 재생 카운터
            public int MatrixHp;           // 사이언스 베슬 디펜시브 매트릭스 보호막
            public int MatrixTicksLeft;
            public int IrradiateTicksLeft; // 이레디에이트 방사능 지속 틱
            public int LockdownTicksLeft;  // 고스트 락다운 / 다크아콘 마엘스트롬 정지 틱
            public int StasisTicksLeft;    // 아비터 스테이시스 무적 동결 틱
            public int EnsnareTicksLeft;   // 퀸 인스네어 둔화 틱
            public int AcidSpores;         // 디바우러 애시드 스포어 중첩 (0..9)
            public int AcidSporeTicksLeft;
            public int LifeTicksLeft;      // 브루들링 등 소환수 수명 (0=영구)
            public bool IsCloaked;         // 레이스·고스트 액티브 클로킹 활성 여부
            public bool IsArbiterCloaked;  // 아비터 주변 은폐 오라 적용 여부 (매 틱 갱신)
            public int RevealTicksLeft;    // EMP·인스네어·플레이그·이레디에이트 강제 노출 틱
            public byte DetectedByMask;    // bit(pid-1): 해당 플레이어 디텍터에 탐지됨 (매 틱 갱신)
#if DEBUG
            public int DebugPlagueOwnerId;
            public int DebugIrradiateOwnerId;
            public int DebugMatrixOwnerId;
#endif

            public UnitOrder Order;
            public int TargetXmm;
            public int TargetYmm;
            public int PatrolAnchorXmm;
            public int PatrolAnchorYmm;
            public int TargetUnitId;
            public UnitStance Stance;
            public bool AutoProductionDisabled;

            // 경제·건설·생산 큐 상태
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

            // 지형·길찾기 상태
            public bool InShallowWater;
            public int HeightLevel;
            public bool UseFlowField;
            public int FlowGoalX;
            public int FlowGoalY;
            public sbyte FormationLane;
            public List<Int2> Path = new List<Int2>(32);
            public int PathIndex;
            public int NextRepathTick;
            public int StuckTicks;
            public int ProgressAnchorXmm;
            public int ProgressAnchorYmm;
            public int ProgressTicks;
        }

        public sealed class ProjectileState
        {
            public int Id;
            public int OwnerId;
            public int SourceUnitId;
            public int TargetUnitId;
            public int Xmm, Ymm;
            public int PrevXmm, PrevYmm;
            public int TargetXmm, TargetYmm;
            public int SpeedPerTickMm;
            public int Damage;
            public DamageType DmgType;
            public int SplashRadiusMm;
            public bool AirOnly;
            public bool GroundOnly;
            public bool IsHoming;
            public ProjectileKind Kind;
            public int BouncesLeft;
            public int HitId1 = -1;
            public int HitId2 = -1;
            public int LifeTicks;
#if DEBUG
            public UnitKind DebugSourceKind;
#endif
        }

        public sealed class SpellZoneState
        {
            public int Id;
            public int OwnerId;
            public SpellZoneKind Kind;
            public int Xmm, Ymm;
            public int RadiusMm;
            public int TicksLeft;
            public int PulseCooldown;
            public int DamagePerPulse;
        }

        public struct AttackEffect
        {
            public int FromXmm, FromYmm, ToXmm, ToYmm;
            public int OwnerId;
            public int SpawnTick;
            public bool HighGroundBonus;
            public byte EffectStyle; // 0=일반, 1=화염/스플래시, 2=힐링빔, 3=시즈/폭발, 4=러커가시, 5=스톰/사이오닉
            public int RadiusMm;     // 스플래시 링 표시용
            public bool FromAir;
            public bool ToAir;
            public byte HitSurface;  // 0=생체(적색), 1=저그유기체(녹/보라), 2=기계(금속스파크), 3=프로토스쉴드(시안육각), 4=건물(파편)
            public DamageType DmgType;
            public UnitKind AttackerKind; // 원작 무기별 연출 구분용 (시각 전용 · 결정론 무관)
            public int AttackerId;        // 유닛 총구/포구 스폰 포인트 조회용 (시각 전용 · 결정론 무관)
        }

        public struct WorkEffect
        {
            public int FromXmm, FromYmm, ToXmm, ToYmm;
            public bool IsBuild;
            public bool IsRich;
            public ResourceType ResourceType;
            public RaceKind Race;
            public int SpawnTick;
        }

        public struct PlannedBuild
        {
            public UnitKind Kind;
            public int Xmm;
            public int Ymm;
        }

        public sealed class PlayerAutoState
        {
            public RaceKind Race = RaceKind.Terran;
            public bool AutoOpsEnabled;
            public AutoGatherPolicy GatherPolicy;
            public bool SaveMode;
            public bool AutoWorker = true;
            public bool AutoJoin = true;
            // 동적 N각형 방사 도형 꼭짓점 신장도 (0..100, 종족별 최대 8종 전투 유닛 대응)
            public readonly int[] TargetMixPct = new int[StarCraftSpecs.MaxMixSlots];
            public int FreeWorkerSpawnTimer;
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
            public List<PlannedBuild> PlannedBuilds = new List<PlannedBuild>(4);

            // 레거시 호환 접근자
            public int TargetInfPct { get => TargetMixPct[0]; set => TargetMixPct[0] = value; }
            public int TargetRngPct { get => TargetMixPct[1]; set => TargetMixPct[1] = value; }
            public int TargetHvyPct { get => TargetMixPct[2]; set => TargetMixPct[2] = value; }

            public bool HasActiveReservation => PlannedBuilds.Count > 0 || (ActiveResearchKind < 0 && ResearchQueue.Count > 0);

            public void Reset(RaceKind race)
            {
                Race = race;
                AutoOpsEnabled = false;
                GatherPolicy = AutoGatherPolicy.Auto;
                SaveMode = false;
                AutoWorker = true;
                AutoJoin = true;
                // 기본 균형 신장도 (최대 12슬롯, 초반 주력 높게 · 특수/마법 적당히)
                int[] defaults = { 85, 65, 55, 45, 75, 75, 65, 60, 50, 45, 50, 45 };
                for (int i = 0; i < StarCraftSpecs.MaxMixSlots; i++)
                    TargetMixPct[i] = defaults[i];
                FreeWorkerSpawnTimer = 0;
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
                PlannedBuilds.Clear();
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

        public string Name => "PlaytestRtsSystem";
        public int Order => 10;

        public TerrainMap Terrain { get; } = new TerrainMap();
        public FlowFieldCache FlowFields { get; }
        public FogOfWarMap FogOfWar { get; } = new FogOfWarMap();

        private readonly DeterministicRandom _rng;
        private readonly List<UnitState> _units = new List<UnitState>(512);
        private readonly List<ResourceNode> _resourceNodes = new List<ResourceNode>(192);
        private readonly List<ExpansionSite> _expansionSites = new List<ExpansionSite>(24);
        private readonly List<ProjectileState> _projectiles = new List<ProjectileState>(128);
        private readonly List<SpellZoneState> _spellZones = new List<SpellZoneState>(32);
        private readonly Dictionary<int, int> _resourceA = new Dictionary<int, int>(16);
        private readonly Dictionary<int, int> _resourceB = new Dictionary<int, int>(16);
        private readonly PlayerAutoState[] _playerAuto = new PlayerAutoState[MaxPlayers + 1];
        private readonly int[] _simAiTrainIndex = new int[MaxPlayers + 1];
        private readonly int[] _simAiWaveCounter = new int[MaxPlayers + 1];
        private readonly List<AttackEffect> _recentEffects = new List<AttackEffect>(128);
        private readonly List<WorkEffect> _recentWorkEffects = new List<WorkEffect>(96);
        private readonly int[] _mixScratch = new int[StarCraftSpecs.MaxMixSlots];

        // 8인 FFA 고속 공간 분할 분리 버퍼 (32x32 셀 = 각 8m x 8m, Zero-GC)
        private const int SepGridDim = 32;
        private const int SepCellShiftMm = 8_000;
        private readonly int[] _sepCellHead = new int[SepGridDim * SepGridDim];
        private readonly int[] _sepNext = new int[2048];

        private int _nextUnitId = 1;
        private int _nextResourceId = 1;
        private int _nextProjectileId = 1;
        private int _nextSpellZoneId = 1;
        private int _trainSpawnCursor;
        private int _winnerPlayerId;

        public IReadOnlyList<UnitState> Units => _units;
        public IReadOnlyList<ResourceNode> ResourceNodes => _resourceNodes;
        public IReadOnlyList<ExpansionSite> ExpansionSites => _expansionSites;
        public IReadOnlyList<ProjectileState> Projectiles => _projectiles;
        public IReadOnlyList<SpellZoneState> SpellZones => _spellZones;
        public IReadOnlyList<AttackEffect> RecentEffects => _recentEffects;
        public IReadOnlyList<WorkEffect> RecentWorkEffects => _recentWorkEffects;
        public int WinnerPlayerId => _winnerPlayerId;

        public PlaytestRtsSystem(DeterministicRandom rng)
        {
            _rng = rng;
            FlowFields = new FlowFieldCache(Terrain);
            for (int i = 0; i <= MaxPlayers; i++)
                _playerAuto[i] = new PlayerAutoState();
        }

        public static bool IsBuilding(UnitKind kind)
            => kind == UnitKind.Base || kind == UnitKind.Barracks || kind == UnitKind.Turret
            || kind == UnitKind.Starport || kind == UnitKind.Factory;

        public static bool IsCombatUnit(UnitKind kind)
            => StarCraftSpecs.IsPlayableCombatUnit(kind);

        public static UnitKind GetProducerBuilding(UnitKind unitKind)
        {
            if (unitKind == UnitKind.Worker) return UnitKind.Base;
            if (StarCraftSpecs.HasCombatSpec(unitKind)) return StarCraftSpecs.GetSpec(unitKind).ProducerBuilding;
            return UnitKind.Base;
        }

        public int GetTeamId(int playerId)
            => (playerId >= 1 && playerId <= MaxPlayers && ConfiguredTeams[playerId] > 0) ? ConfiguredTeams[playerId] : -playerId;

        public bool IsEnemy(int pA, int pB)
        {
            if (pA == pB) return false;
            if (pA >= 1 && pA <= MaxPlayers && pB >= 1 && pB <= MaxPlayers)
            {
                int tA = ConfiguredTeams[pA];
                int tB = ConfiguredTeams[pB];
                if (tA > 0 && tA == tB) return false;
            }
            return true;
        }

        /// <summary>유닛이 현재 은폐 상태인지 판정 (영구은폐·액티브클로킹·러커버로우·마인매설·아비터필드, 강제노출 시 해제).</summary>
        public bool IsUnitCloaked(UnitState u)
        {
            if (u == null || u.Hp <= 0 || u.RevealTicksLeft > 0 || u.IsUnderConstruction) return false;
            if (StarCraftSpecs.IsPermanentCloakKind(u.Kind)) return true;
            if (StarCraftSpecs.CanActiveCloak(u.Kind) && u.IsCloaked) return true;
            if (u.Kind == UnitKind.Lurker && u.IsBurrowed) return true;
            if (u.Kind == UnitKind.SpiderMine && u.IsBurrowed) return true;
            if (u.IsArbiterCloaked) return true;
            return false;
        }

        /// <summary>특정 플레이어가 대상 유닛의 은폐를 간파(탐지)하고 있는지 여부.</summary>
        public bool IsUnitDetectedBy(UnitState target, int viewerPlayerId)
        {
            if (target == null || target.Hp <= 0) return false;
            if (viewerPlayerId < 1 || viewerPlayerId > MaxPlayers) return true;
            if (!IsEnemy(viewerPlayerId, target.OwnerId)) return true;
            if (!IsUnitCloaked(target)) return true;
            return (target.DetectedByMask & (1 << (viewerPlayerId - 1))) != 0;
        }

        /// <summary>전장의 안개 + 은폐/디텍팅을 모두 고려한 최종 가시성 판정.</summary>
        public bool IsUnitVisibleToPlayer(UnitState target, int viewerPlayerId)
        {
            if (target == null || target.Hp <= 0) return false;
            if (viewerPlayerId < 1 || viewerPlayerId > MaxPlayers) return true;
            if (!IsEnemy(viewerPlayerId, target.OwnerId)) return true;
            if (!FogOfWar.IsVisibleAtMm(viewerPlayerId, target.Xmm, target.Ymm)) return false;
            return IsUnitDetectedBy(target, viewerPlayerId);
        }

        /// <summary>아비터 은폐 오라 및 모든 디텍터(터렛·베슬·옵저버·오버로드)의 탐지 비트마스크를 결정론적으로 갱신.</summary>
        private void UpdateCloakingAndDetection()
        {
            int count = _units.Count;
            for (int i = 0; i < count; i++)
            {
                var u = _units[i];
                u.IsArbiterCloaked = false;
                u.DetectedByMask = 0;
            }

            // 1) 아비터 주변 11m 아군 은폐 오라 (건물·다른 아비터 제외, 동결/락다운 시 비활성)
            long arbR2 = (long)StarCraftSpecs.ArbiterCloakRadiusMm * StarCraftSpecs.ArbiterCloakRadiusMm;
            for (int i = 0; i < count; i++)
            {
                var arb = _units[i];
                if (arb.Hp <= 0 || arb.Kind != UnitKind.Arbiter || arb.IsUnderConstruction || arb.StasisTicksLeft > 0 || arb.LockdownTicksLeft > 0) continue;
                for (int j = 0; j < count; j++)
                {
                    var ally = _units[j];
                    if (ally.Hp <= 0 || ally.OwnerId != arb.OwnerId || ally.Kind == UnitKind.Arbiter || IsBuilding(ally.Kind)) continue;
                    long dx = ally.Xmm - arb.Xmm, dy = ally.Ymm - arb.Ymm;
                    if (dx * dx + dy * dy <= arbR2)
                        ally.IsArbiterCloaked = true;
                }
            }

            // 2) 디텍터(방어타워 16m · 베슬/옵저버/오버로드 22m) 적 은폐 탐지 비트마스크 갱신
            for (int i = 0; i < count; i++)
            {
                var det = _units[i];
                if (det.Hp <= 0 || det.IsUnderConstruction || det.StasisTicksLeft > 0 || det.LockdownTicksLeft > 0) continue;
                int detRange = StarCraftSpecs.GetDetectorRangeMm(det.Kind);
                if (detRange <= 0) continue;
                long detR2 = (long)detRange * detRange;
                byte maskBit = (byte)(1 << (det.OwnerId - 1));
                for (int j = 0; j < count; j++)
                {
                    var tgt = _units[j];
                    if (tgt.Hp <= 0 || !IsEnemy(det.OwnerId, tgt.OwnerId) || !IsUnitCloaked(tgt)) continue;
                    long dx = tgt.Xmm - det.Xmm, dy = tgt.Ymm - det.Ymm;
                    if (dx * dx + dy * dy <= detR2)
                        tgt.DetectedByMask |= maskBit;
                }
            }
        }

        public RaceKind GetPlayerRace(int playerId)
            => (playerId >= 1 && playerId <= MaxPlayers) ? _playerAuto[playerId].Race : RaceKind.Terran;

        public PlayerAutoState GetPlayerAuto(int playerId)
            => (playerId >= 1 && playerId <= MaxPlayers) ? _playerAuto[playerId] : _playerAuto[0];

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
                if (u.Hp <= 0 || u.OwnerId != playerId) continue;
                if (StarCraftSpecs.IsSubEntity(u.Kind)) continue;
                if (includeBase || !IsBuilding(u.Kind)) c++;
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

        public static void GetResearchInfo(ResearchKind kind, int nextLv, out int costA, out int costB, out int durationTicks)
        {
            int scale = Math.Max(1, nextLv);
            switch (kind)
            {
                case ResearchKind.Weapon:          costA = 100 + (scale - 1) * 75; costB = 100 + (scale - 1) * 75; durationTicks = 700 + (scale - 1) * 200; break;
                case ResearchKind.Armor:           costA = 100 + (scale - 1) * 75; costB = 100 + (scale - 1) * 75; durationTicks = 700 + (scale - 1) * 200; break;
                case ResearchKind.GatherSpeed:     costA = 100 + (scale - 1) * 50; costB = 0;                      durationTicks = 600 + (scale - 1) * 150; break;
                case ResearchKind.ProductionSpeed: costA = 100 + (scale - 1) * 50; costB = 50 + (scale - 1) * 25;  durationTicks = 600 + (scale - 1) * 150; break;
                default:                           costA = 100;                    costB = 0;                      durationTicks = 600; break;
            }
        }

        public int GetGatherDurationTicks(ResourceType type, int ownerId = 0)
        {
            int baseTicks = type == ResourceType.TypeB ? GatherDurationTypeBTicks : GatherDurationTypeATicks;
            int bonus = (ownerId >= 1 && ownerId <= MaxPlayers) ? _playerAuto[ownerId].GatherLv * 18 : 0;
            int pct = GatherSpeedPercent + bonus;
            if (pct < 10) pct = 10;
            return Math.Max(5, baseTicks * 100 / pct);
        }

        public static int GetBaseUnitTrainTicks(UnitKind kind)
        {
            if (kind == UnitKind.Worker) return 260; // 13.0초 (스타 SCV/프로브/드론 Fastest 기준)
            if (StarCraftSpecs.HasCombatSpec(kind)) return StarCraftSpecs.GetSpec(kind).TrainTicks;
            return 260;
        }

        public int GetUnitTrainTicks(UnitKind kind, int ownerId = 0)
        {
            int baseTicks = GetBaseUnitTrainTicks(kind);
            int bonus = (ownerId >= 1 && ownerId <= MaxPlayers) ? _playerAuto[ownerId].ProdLv * 18 : 0;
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

        public static void GetUnitCost(UnitKind kind, out int costA, out int costB)
        {
            if (StarCraftSpecs.HasCombatSpec(kind))
            {
                ref readonly var sp = ref StarCraftSpecs.GetSpec(kind);
                costA = sp.CostA;
                costB = sp.CostB;
                return;
            }
            switch (kind)
            {
                case UnitKind.Worker:   costA = 50;  costB = 0;   break;
                case UnitKind.Base:     costA = 400; costB = 0;   break;
                case UnitKind.Barracks: costA = 150; costB = 0;   break;
                case UnitKind.Factory:  costA = 200; costB = 100; break;
                case UnitKind.Starport: costA = 150; costB = 100; break;
                case UnitKind.Turret:   costA = 100; costB = 0;   break;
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
            // 스타크래프트 브루드워 Fastest 기준 건설 시간 (20Hz 틱)
            switch (kind)
            {
                case UnitKind.Base:     return 1100; // 55.0초 (커맨드센터·넥서스·해처리)
                case UnitKind.Barracks: return 720;  // 36.0초 (배럭·게이트웨이·스포닝풀)
                case UnitKind.Factory:  return 840;  // 42.0초 (팩토리·로보틱스·진화굴)
                case UnitKind.Starport: return 840;  // 42.0초 (스타포트·스타게이트·스파이어)
                case UnitKind.Turret:   return 400;  // 20.0초 (미사일터렛·포톤캐논·콜로니)
                default:                return 600;
            }
        }

        public static int GetUnitRadiusMm(UnitKind kind)
        {
            if (StarCraftSpecs.HasCombatSpec(kind)) return StarCraftSpecs.GetSpec(kind).RadiusMm;
            switch (kind)
            {
                case UnitKind.Base:     return 2_400;
                case UnitKind.Barracks: return 2_000;
                case UnitKind.Factory:  return 2_150;
                case UnitKind.Starport: return 2_050;
                case UnitKind.Turret:   return 1_300;
                case UnitKind.Worker:   return 720;
                default:                return 850;
            }
        }

        public void ResetForSimulation()
        {
            Terrain.BuildMap(SelectedMap);
            Terrain.ResetDiagnostics();
            FlowFields.Clear(resetStats: true);
            _units.Clear();
            _resourceNodes.Clear();
            _expansionSites.Clear();
            _projectiles.Clear();
            _spellZones.Clear();
            _resourceA.Clear();
            _resourceB.Clear();
            for (int p = 0; p <= MaxPlayers; p++)
            {
                var r = (p >= 1 && p <= MaxPlayers) ? ConfiguredRaces[p] : RaceKind.Terran;
                _playerAuto[p].Reset(r);
                _simAiTrainIndex[p] = 0;
                _simAiWaveCounter[p] = 0;
            }
            _recentEffects.Clear();
            _recentWorkEffects.Clear();
            _nextUnitId = 1;
            _nextResourceId = 1;
            _nextProjectileId = 1;
            _nextSpellZoneId = 1;
            _trainSpawnCursor = 0;
            _winnerPlayerId = 0;

            int players = Clamp(ActivePlayerCount, 2, MaxPlayers);
            for (int p = 1; p <= players; p++)
            {
                _resourceA[p] = StartResourceA;
                _resourceB[p] = StartResourceB;
            }

            if (SelectedMap == MapKind.CanyonOutpost)
            {
                // 신규 캠페인·협곡 전초기지 전용 자원 및 스타팅 배치
                AddHuntersCluster(128_000, 50_000, 0, -1, isMain: true, isRich: false);
                AddHuntersCluster(74_000, 204_000, -1, 1, isMain: true, isRich: false);
                AddHuntersCluster(182_000, 204_000, 1, 1, isMain: true, isRich: false);
                AddHuntersCluster(128_000, 132_000, 0, 1, isMain: false, isRich: true);

                int[,] canyonStarts =
                {
                    { 128_000, 50_000,  0, -1 },
                    {  74_000, 204_000, -1,  1 },
                    { 182_000, 204_000,  1,  1 },
                    {  42_000, 52_000,  -1, -1 },
                    { 214_000, 52_000,   1, -1 },
                    {  42_000, 210_000, -1,  1 },
                    { 214_000, 210_000,  1,  1 },
                    { 128_000, 214_000,  0,  1 },
                };
                for (int i = 0; i < players; i++)
                    SpawnStartingForce(i + 1, canyonStarts[i, 0], canyonStarts[i, 1], canyonStarts[i, 2], canyonStarts[i, 3]);
            }
            else
            {
                SpawnHuntersResourceNodes();

                // 2인 = 대각/맞은편(12시 vs 6시), 4인 = 십자(12·3·6·9시), 8인 = 헌터 8방 풀배치!
                int[] slotIndices;
                if (players <= 2) slotIndices = new[] { 0, 4 };
                else if (players <= 4) slotIndices = new[] { 0, 2, 4, 6 };
                else slotIndices = new[] { 0, 1, 2, 3, 4, 5, 6, 7 };

                for (int i = 0; i < players; i++)
                {
                    int pid = i + 1;
                    var hb = TerrainMap.HuntersBases[slotIndices[i % slotIndices.Length]];
                    int bx = hb.MainX * TerrainMap.TileSizeMm;
                    int by = hb.MainY * TerrainMap.TileSizeMm;
                    SpawnStartingForce(pid, bx, by, hb.OutDirX, hb.OutDirY);
                }
            }

            FogOfWar.Reset(Terrain);
            FogOfWar.UpdateAll(this);
        }

        private void SpawnHuntersResourceNodes()
        {
            // 1) 8개 헌터 본진 (각 7 미네랄 × 1,500 + 2 가스 × 5,000) & 8개 앞마당 (각 5 미네랄 × 1,500 + 2 가스 × 5,000)
            for (int i = 0; i < TerrainMap.HuntersBases.Length; i++)
            {
                var hb = TerrainMap.HuntersBases[i];
                int mx = hb.MainX * TerrainMap.TileSizeMm;
                int my = hb.MainY * TerrainMap.TileSizeMm;
                AddHuntersCluster(mx, my, hb.OutDirX, hb.OutDirY, isMain: true, isRich: false);

                int nx = hb.NatX * TerrainMap.TileSizeMm;
                int ny = hb.NatY * TerrainMap.TileSizeMm;
                // 앞마당 자원은 경사로 반대쪽 측면(접선 방향)에 호형 배치해 입구를 막지 않음
                int sideX = -hb.OutDirY;
                int sideY = hb.OutDirX;
                AddHuntersCluster(nx, ny, sideX, sideY, isMain: false, isRich: false);
            }

            // 2) 정중앙 고지대 (풍부한 미네랄 6 × 3,000 + 풍부한 가스 3 × 5,000)
            _expansionSites.Add(new ExpansionSite(128_000, 128_000, isMain: false, isRich: true));
            AddResourceNode(120_000, 122_000, 3000, true, ResourceType.TypeA);
            AddResourceNode(120_000, 128_000, 3000, true, ResourceType.TypeA);
            AddResourceNode(120_000, 134_000, 3000, true, ResourceType.TypeA);
            AddResourceNode(136_000, 122_000, 3000, true, ResourceType.TypeA);
            AddResourceNode(136_000, 128_000, 3000, true, ResourceType.TypeA);
            AddResourceNode(136_000, 134_000, 3000, true, ResourceType.TypeA);
            AddResourceNode(128_000, 119_000, 5000, true, ResourceType.TypeB);
            AddResourceNode(128_000, 137_000, 5000, true, ResourceType.TypeB);
            AddResourceNode(123_000, 136_000, 5000, true, ResourceType.TypeB);
        }

        private void AddHuntersCluster(int siteX, int siteY, int outX, int outY, bool isMain, bool isRich)
        {
            _expansionSites.Add(new ExpansionSite(siteX, siteY, isMain, isRich));

            // 정수 정규화 외곽 방향(fx, fy)과 수직 방향(px, py) (길이 1000)
            int len = IntSqrt((long)outX * outX * 1_000_000L + (long)outY * outY * 1_000_000L);
            if (len <= 0) len = 1000;
            int fx = outX * 1_000_000 / len;
            int fy = outY * 1_000_000 / len;
            int px = -fy;
            int py = fx;

            int minCount = isMain ? 7 : 5;
            int spread = isMain ? 3_400 : 3_200;
            int distOut = isMain ? 11_000 : 10_200;
            int half = minCount / 2;

            for (int k = 0; k < minCount; k++)
            {
                int slot = k - half;
                int curveBack = Math.Abs(slot) * Math.Abs(slot) * 420;
                int d = distOut - curveBack;
                int s = slot * spread;
                int rx = Clamp(siteX + (fx * d + px * s) / 1000, 4_000, MapWidthMm - 4_000);
                int ry = Clamp(siteY + (fy * d + py * s) / 1000, 4_000, MapHeightMm - 4_000);
                AddResourceNode(rx, ry, isRich ? 3000 : 1500, isRich, ResourceType.TypeA);
            }

            // 베스핀 가스(TypeB) 2개 — 미네랄 라인 양쪽 측면
            int gasDist = isMain ? 9_500 : 8_800;
            int gasSide = isMain ? 10_500 : 9_200;
            int gx1 = Clamp(siteX + (fx * gasDist + px * gasSide) / 1000, 4_000, MapWidthMm - 4_000);
            int gy1 = Clamp(siteY + (fy * gasDist + py * gasSide) / 1000, 4_000, MapHeightMm - 4_000);
            int gx2 = Clamp(siteX + (fx * gasDist - px * gasSide) / 1000, 4_000, MapWidthMm - 4_000);
            int gy2 = Clamp(siteY + (fy * gasDist - py * gasSide) / 1000, 4_000, MapHeightMm - 4_000);
            AddResourceNode(gx1, gy1, 5000, isRich, ResourceType.TypeB);
            AddResourceNode(gx2, gy2, 5000, isRich, ResourceType.TypeB);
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

        /// <summary>스타크래프트 정통 시작: 본진 1개 + 초기 일꾼 4기(SCV/프로브/드론) 미네랄 자동 투입!</summary>
        private void SpawnStartingForce(int playerId, int baseX, int baseY, int outX, int outY)
        {
            SpawnUnit(playerId, UnitKind.Base, baseX, baseY);

            int[,] offsets = { { -3_200, -1_400 }, { 3_200, -1_400 }, { -3_200, 1_400 }, { 3_200, 1_400 } };
            for (int i = 0; i < 4; i++)
            {
                int wx = baseX + outX * 3_200 + offsets[i, 0] / 2;
                int wy = baseY + outY * 3_200 + offsets[i, 1] / 2;
                var w = SpawnUnit(playerId, UnitKind.Worker, wx, wy);
                AssignWorkerToBestResource(w, ResourceType.TypeA, baseX, baseY);
            }
        }

        public UnitState SpawnUnit(int ownerId, UnitKind kind, int xMm, int yMm, bool underConstruction = false, bool ejectOverlapping = true)
        {
            bool isBldg = IsBuilding(kind);
            bool isFlying = StarCraftSpecs.IsFlying(kind);
            if (!isBldg && !isFlying && !Terrain.IsPassableAtMm(xMm, yMm))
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
            xMm = Clamp(xMm, 2_500, MapWidthMm - 2_500);
            yMm = Clamp(yMm, 2_500, MapHeightMm - 2_500);

            var race = GetPlayerRace(ownerId);
            int hp, shield = 0, energy = 0, maxEnergy = 0, armor = 0;
            int speed = 0, range = 0, dmg = 0, cd = 0, radius = GetUnitRadiusMm(kind), turnRate = 18;
            int mines = 0;

            if (isBldg)
            {
                StarCraftSpecs.GetBuildingStats(kind, race, out hp, out shield, out armor, out int gDmg, out int aDmg, out range, out cd, out _);
                dmg = Math.Max(gDmg, aDmg);
                turnRate = kind == UnitKind.Turret ? 22 : 0;
            }
            else if (kind == UnitKind.Worker)
            {
                StarCraftSpecs.GetWorkerStats(race, out hp, out shield, out armor, out dmg);
                speed = 270; range = 2_600; cd = 16; turnRate = 24;
            }
            else
            {
                ref readonly var sp = ref StarCraftSpecs.GetSpec(kind);
                hp = sp.MaxHp;
                shield = sp.MaxShield;
                maxEnergy = sp.MaxEnergy;
                energy = maxEnergy > 0 ? Math.Min(maxEnergy, 750) : 0; // 시작 에너지 75
                armor = sp.Armor;
                speed = sp.SpeedPerTickMm;
                range = Math.Max(sp.GroundRangeMm, sp.AirRangeMm);
                dmg = Math.Max(sp.GroundDamage, sp.AirDamage);
                cd = sp.GroundCooldownTicks > 0 ? sp.GroundCooldownTicks : sp.AirCooldownTicks;
                turnRate = sp.TurnRateDeg;
                mines = sp.HasMines ? 3 : 0;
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
                Shield = underConstruction ? Math.Max(0, shield / 10) : shield,
                MaxShield = shield,
                Energy = energy,
                MaxEnergy = maxEnergy,
                Armor = armor,
                SpeedPerTickMm = speed,
                AttackRangeMm = range,
                AttackDamage = dmg,
                AttackCooldownTicks = cd,
                CooldownLeft = 0,
                FacingDeg = initFacing,
                PrevFacingDeg = initFacing,
                TurnRateDegPerTick = turnRate,
                IsFlying = isFlying,
                MinesLeft = mines,
                ParentUnitId = -1,
                Order = UnitOrder.Idle,
                TargetXmm = xMm,
                TargetYmm = yMm,
                TargetUnitId = -1,
                TargetResourceId = -1,
                CarryType = ResourceType.TypeA,
                DesiredResourceType = ResourceType.TypeA,
                IsUnderConstruction = underConstruction,
                BuildProgress = 0,
                BuildTotalTicks = buildTotal,
                InShallowWater = !isFlying && Terrain.GetTerrainAtMm(xMm, yMm) == TileTerrain.ShallowWater,
                HeightLevel = isFlying ? 3 : Terrain.GetHeightAtMm(xMm, yMm),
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
                if (other.Id == bldg.Id || other.Hp <= 0 || IsBuilding(other.Kind) || other.IsFlying) continue;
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
                other.Xmm = Clamp(safe.X * TerrainMap.TileSizeMm + 500, 2_000, MapWidthMm - 2_000);
                other.Ymm = Clamp(safe.Y * TerrainMap.TileSizeMm + 500, 2_000, MapHeightMm - 2_000);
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
                if (_resourceNodes[i].OccupiedByUnitId == u.Id) _resourceNodes[i].OccupiedByUnitId = -1;
        }

        private void ValidateResourceOccupancy()
        {
            for (int i = 0; i < _resourceNodes.Count; i++)
            {
                var node = _resourceNodes[i];
                if (node.OccupiedByUnitId < 0) continue;
                if (node.Remaining <= 0) { node.OccupiedByUnitId = -1; continue; }
                var occ = FindUnit(node.OccupiedByUnitId);
                if (occ == null || occ.Hp <= 0 || occ.Kind != UnitKind.Worker ||
                    occ.Order != UnitOrder.Gather || occ.TargetResourceId != node.Id || occ.CarryAmount > 0)
                    node.OccupiedByUnitId = -1;
            }
        }

        private int GetNodeRemainingWorkTicks(ResourceNode node)
        {
            if (node == null || node.OccupiedByUnitId < 0) return 0;
            var occ = FindUnit(node.OccupiedByUnitId);
            if (occ == null || occ.Hp <= 0) return 0;
            int total = GetGatherDurationTicks(node.Type, occ.OwnerId);
            int rem = total - occ.GatherWorkTicks;
            return rem < 1 ? 1 : rem;
        }

        public ResourceNode FindBestResourceNode(
            int fromXmm, int fromYmm, ResourceType? requiredType = null,
            int maxDistMm = 400_000, int ownerIdForSafety = 0, int workerId = -1, int clusterLimitMm = 30_000)
        {
            long maxD2 = (long)maxDistMm * maxDistMm;
            long clusterD2 = (long)clusterLimitMm * clusterLimitMm;

            ResourceNode bestFreeLocal = null; long bestFreeLocalD2 = long.MaxValue;
            ResourceNode bestEarliestLocal = null; int bestEarliestLocalRem = int.MaxValue; long bestEarliestLocalD2 = long.MaxValue;
            ResourceNode bestFreeGlobal = null; long bestFreeGlobalD2 = long.MaxValue;
            ResourceNode bestEarliestGlobal = null; int bestEarliestGlobalRem = int.MaxValue; long bestEarliestGlobalD2 = long.MaxValue;
            ResourceNode bestFallback = null; long bestFallbackD2 = long.MaxValue;

            for (int i = 0; i < _resourceNodes.Count; i++)
            {
                var n = _resourceNodes[i];
                if (n.Remaining <= 0) continue;
                if (requiredType.HasValue && n.Type != requiredType.Value) continue;

                long dx = n.Xmm - fromXmm, dy = n.Ymm - fromYmm;
                long d2 = dx * dx + dy * dy;
                if (d2 > maxD2) continue;

                if (d2 < bestFallbackD2 || (d2 == bestFallbackD2 && bestFallback != null && n.Id < bestFallback.Id))
                { bestFallbackD2 = d2; bestFallback = n; }

                if (ownerIdForSafety > 0 && IsNearEnemyBase(ownerIdForSafety, n.Xmm, n.Ymm)) continue;

                bool isFree = n.OccupiedByUnitId < 0 || (workerId > 0 && n.OccupiedByUnitId == workerId);
                int remTicks = isFree ? 0 : GetNodeRemainingWorkTicks(n);

                if (d2 <= clusterD2)
                {
                    if (isFree)
                    {
                        if (d2 < bestFreeLocalD2 || (d2 == bestFreeLocalD2 && bestFreeLocal != null && n.Id < bestFreeLocal.Id))
                        { bestFreeLocalD2 = d2; bestFreeLocal = n; }
                    }
                    else if (remTicks < bestEarliestLocalRem || (remTicks == bestEarliestLocalRem && (d2 < bestEarliestLocalD2 || (d2 == bestEarliestLocalD2 && bestEarliestLocal != null && n.Id < bestEarliestLocal.Id))))
                    { bestEarliestLocalRem = remTicks; bestEarliestLocalD2 = d2; bestEarliestLocal = n; }
                }

                if (isFree)
                {
                    if (d2 < bestFreeGlobalD2 || (d2 == bestFreeGlobalD2 && bestFreeGlobal != null && n.Id < bestFreeGlobal.Id))
                    { bestFreeGlobalD2 = d2; bestFreeGlobal = n; }
                }
                else if (remTicks < bestEarliestGlobalRem || (remTicks == bestEarliestGlobalRem && (d2 < bestEarliestGlobalD2 || (d2 == bestEarliestGlobalD2 && bestEarliestGlobal != null && n.Id < bestEarliestGlobal.Id))))
                { bestEarliestGlobalRem = remTicks; bestEarliestGlobalD2 = d2; bestEarliestGlobal = n; }
            }

            if (bestFreeLocal != null) return bestFreeLocal;
            if (bestEarliestLocal != null) return bestEarliestLocal;
            if (bestFreeGlobal != null) return bestFreeGlobal;
            if (bestEarliestGlobal != null) return bestEarliestGlobal;
            return bestFallback;
        }

        private bool IsNearEnemyBase(int myPlayerId, int xMm, int yMm)
        {
            const long dangerR2 = 25_000L * 25_000L;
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
            if (xMm < 5_000 || xMm > MapWidthMm - 5_000 || yMm < 5_000 || yMm > MapHeightMm - 5_000)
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
                long minD = radius + u.RadiusMm + 2_200;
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

        private void AssignWorkerToBestResource(UnitState w, ResourceType preferredType, int refXmm, int refYmm)
        {
            if (w == null || w.Kind != UnitKind.Worker || w.Hp <= 0) return;
            ReleaseWorkerResourceLock(w);
            w.IsWaitingForResource = false;

            var node = FindBestResourceNode(refXmm, refYmm, preferredType, 400_000, w.OwnerId, w.Id)
                    ?? FindBestResourceNode(refXmm, refYmm, null, 400_000, w.OwnerId, w.Id);
            if (node == null) { w.Order = UnitOrder.Idle; w.TargetResourceId = -1; return; }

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
            AssignWorkerToBestResource(w, w.DesiredResourceType, myBase != null ? myBase.Xmm : w.Xmm, myBase != null ? myBase.Ymm : w.Ymm);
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

        /// <summary>특정 좌표 반경 내 아군 일꾼 수를 결정론적으로 계산합니다.</summary>
        public int CountNearbyWorkers(int ownerId, int xMm, int yMm, int radiusMm = 22_000)
        {
            int wCnt = 0;
            long r2 = (long)radiusMm * radiusMm;
            for (int j = 0; j < _units.Count; j++)
            {
                var w = _units[j];
                if (w.OwnerId != ownerId || w.Kind != UnitKind.Worker || w.Hp <= 0) continue;
                long dx = w.Xmm - xMm, dy = w.Ymm - yMm;
                if (dx * dx + dy * dy <= r2) wCnt++;
            }
            return wCnt;
        }

        /// <summary>완공된 아군 본진/멀티 중 인근 일꾼 수가 가장 적은 기지를 결정론적으로 반환합니다.</summary>
        public UnitState FindLeastSaturatedBase(int ownerId)
        {
            UnitState best = null;
            int bestWorkers = int.MaxValue;
            for (int i = 0; i < _units.Count; i++)
            {
                var b = _units[i];
                if (b.OwnerId != ownerId || b.Kind != UnitKind.Base || b.Hp <= 0 || b.IsUnderConstruction) continue;
                int wCnt = CountNearbyWorkers(ownerId, b.Xmm, b.Ymm, 22_000);
                if (wCnt < bestWorkers || (wCnt == bestWorkers && best != null && b.Id < best.Id))
                {
                    bestWorkers = wCnt;
                    best = b;
                }
            }
            return best;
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
                long dx = u.Xmm - fromXmm, dy = u.Ymm - fromYmm;
                long d2 = dx * dx + dy * dy;
                if (d2 < bestD2 || (d2 == bestD2 && best != null && u.Id < best.Id)) { bestD2 = d2; best = u; }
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
                long dx = u.Xmm - fromXmm, dy = u.Ymm - fromYmm;
                long d2 = dx * dx + dy * dy;
                if (d2 < bestD2 || (d2 == bestD2 && best != null && u.Id < best.Id)) { bestD2 = d2; best = u; }
            }
            return best;
        }

        #region 커맨드 처리 (결정론)

        public void IssueMove(int playerId, int[] unitIds, int targetX, int targetY, bool attackMove)
        {
            if (unitIds == null || unitIds.Length == 0) return;
            targetX = Clamp(targetX, 2_500, MapWidthMm - 2_500);
            targetY = Clamp(targetY, 2_500, MapHeightMm - 2_500);

            long sumX = 0, sumY = 0;
            int validCount = 0;
            for (int i = 0; i < unitIds.Length; i++)
            {
                var u = FindUnit(unitIds[i]);
                if (u == null || u.OwnerId != playerId || u.Hp <= 0 || IsBuilding(u.Kind) || StarCraftSpecs.IsSubEntity(u.Kind)) continue;
                sumX += u.Xmm; sumY += u.Ymm; validCount++;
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
                if (u == null || u.OwnerId != playerId || u.Hp <= 0 || IsBuilding(u.Kind) || StarCraftSpecs.IsSubEntity(u.Kind)) continue;
                ReleaseWorkerResourceLock(u);
                u.IsWaitingForResource = false;

                // 시즈모드/버로우 상태에서 이동 명령 시 자동 해제 시작!
                if ((u.IsSieged || u.IsBurrowed) && u.MorphTicksLeft <= 0)
                    u.MorphTicksLeft = StarCraftSpecs.MorphDurationTicks;

                int row = i / cols, col = i % cols;
                int ox = (col - cols / 2) * spacing;
                int oy = (row - (unitIds.Length / cols) / 2) * spacing;
                int gx = Clamp(targetX + ox, 2_500, MapWidthMm - 2_500);
                int gy = Clamp(targetY + oy, 2_500, MapHeightMm - 2_500);

                if (u.IsFlying)
                {
                    u.Order = attackMove ? UnitOrder.AttackMove : UnitOrder.Move;
                    u.TargetXmm = gx;
                    u.TargetYmm = gy;
                    u.TargetUnitId = -1;
                    u.UseFlowField = false;
                    u.Path.Clear();
                    u.PathIndex = 0;
                    continue;
                }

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
                    u.FormationLane = (sbyte)Clamp(col - cols / 2, -2, 2);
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
                if (u == null || u.OwnerId != playerId || u.Hp <= 0 || IsBuilding(u.Kind) || StarCraftSpecs.IsSubEntity(u.Kind)) continue;
                ReleaseWorkerResourceLock(u);
                u.IsWaitingForResource = false;
                u.UseFlowField = false;
                u.Order = UnitOrder.AttackUnit;
                u.TargetUnitId = targetEntityId;
                u.GatherWorkTicks = 0;
                if (!u.IsFlying)
                {
                    Terrain.FindPath(u.Xmm, u.Ymm, target.Xmm, target.Ymm, u.Path);
                    u.PathIndex = 0;
                    u.NextRepathTick = 0;
                }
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
                        { bestD2 = d2; freeInCluster = n; }
                    }
                    targetNode = freeInCluster ?? FindBestResourceNode(primaryNode.Xmm, primaryNode.Ymm, primaryNode.Type, 400_000, playerId, u.Id, 28_000) ?? primaryNode;
                }

                batchAssigned?.Add(targetNode.Id);
                if (u.TargetResourceId != targetNode.Id) ReleaseWorkerResourceLock(u);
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
            if (!CanPlaceBuilding(kind, targetXmm, targetYmm)) return;
            if (!CanAfford(playerId, costA, costB))
            {
                if (playerId >= 1 && playerId <= MaxPlayers && _playerAuto[playerId].AutoOpsEnabled && _playerAuto[playerId].PlannedBuilds.Count < 3)
                {
                    var plans = _playerAuto[playerId].PlannedBuilds;
                    bool overlap = false;
                    int rNew = GetUnitRadiusMm(kind);
                    for (int i = 0; i < plans.Count; i++)
                    {
                        long minD = rNew + GetUnitRadiusMm(plans[i].Kind) + 2_000;
                        long pdx = plans[i].Xmm - targetXmm, pdy = plans[i].Ymm - targetYmm;
                        if (pdx * pdx + pdy * pdy < minD * minD) { overlap = true; break; }
                    }
                    if (!overlap) plans.Add(new PlannedBuild { Kind = kind, Xmm = targetXmm, Ymm = targetYmm });
                }
                return;
            }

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
                    long d2 = dx * dx + dy * dy + (u.Order == UnitOrder.Construct ? 5_000_000_000L : 0L);
                    if (d2 < bestD2 || (d2 == bestD2 && best != null && u.Id < best.Id)) { bestD2 = d2; best = u; }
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
            if (kind != UnitKind.Worker && !StarCraftSpecs.IsPlayableCombatUnit(kind)) return;
            if (kind != UnitKind.Worker && StarCraftSpecs.GetSpec(kind).Race != GetPlayerRace(playerId)) return;

            GetUnitCost(kind, out int costA, out int costB);
            if (!CanAfford(playerId, costA, costB)) return;
            if (CountUnitsIncludingQueued(playerId) >= MaxUnitsPerPlayer) return;
            if (kind == UnitKind.Worker && CountUnitsOfKindIncludingQueued(playerId, UnitKind.Worker) >= MaxWorkersPerPlayer) return;

            UnitKind producerKind = GetProducerBuilding(kind);
            UnitState bestProducer = null;
            int bestQueueLen = int.MaxValue, bestRemTicks = int.MaxValue, bestNearWorkers = int.MaxValue;

            for (int i = 0; i < _units.Count; i++)
            {
                var u = _units[i];
                if (u.OwnerId != playerId || u.Hp <= 0 || u.Kind != producerKind || u.IsUnderConstruction || u.TrainQueue.Count >= MaxTrainQueue) continue;
                int qLen = u.TrainQueue.Count;
                int rem = qLen > 0 ? Math.Max(0, u.TrainTotalTicks - u.TrainProgress) : 0;
                int nearW = kind == UnitKind.Worker ? CountNearbyWorkers(playerId, u.Xmm, u.Ymm, 22_000) : 0;
                bool better = qLen < bestQueueLen
                    || (qLen == bestQueueLen && rem < bestRemTicks)
                    || (qLen == bestQueueLen && rem == bestRemTicks && nearW < bestNearWorkers)
                    || (qLen == bestQueueLen && rem == bestRemTicks && nearW == bestNearWorkers && bestProducer != null && u.Id < bestProducer.Id);
                if (better)
                { bestQueueLen = qLen; bestRemTicks = rem; bestNearWorkers = nearW; bestProducer = u; }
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
            if (b == null || b.Hp <= 0 || b.OwnerId != playerId || b.IsUnderConstruction || b.TrainQueue.Count >= MaxTrainQueue) return;

            UnitKind kind;
            if (b.Kind == UnitKind.Base) kind = UnitKind.Worker;
            else
            {
                var race = GetPlayerRace(playerId);
                var roster = StarCraftSpecs.GetRaceCombatUnits(race);
                kind = UnitKind.Worker;
                for (int i = 0; i < roster.Length; i++)
                {
                    if (StarCraftSpecs.GetSpec(roster[i]).ProducerBuilding == b.Kind)
                    { kind = roster[i]; break; }
                }
                if (kind == UnitKind.Worker) return;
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

            int spawnCount = StarCraftSpecs.HasCombatSpec(kind) ? StarCraftSpecs.GetSpec(kind).SpawnCount : 1;
            int dirX = spawner.Xmm < MapWidthMm / 2 ? 1 : -1;
            int dirY = spawner.Ymm < MapHeightMm / 2 ? 1 : -1;
            int unitRad = GetUnitRadiusMm(kind);
            int spawnDist = spawner.RadiusMm + unitRad + 950;
            bool isFlying = StarCraftSpecs.IsFlying(kind);

            for (int sc = 0; sc < spawnCount; sc++)
            {
                int sx = spawner.Xmm + dirX * spawnDist + _rng.Range(-900, 901);
                int sy = spawner.Ymm + dirY * spawnDist + _rng.Range(-900, 901);

                if (!isFlying && !IsSafeSpawnSpot(sx, sy, unitRad, spawner.HeightLevel))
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
                            { sx = fx; sy = fy; foundSpot = true; break; }
                        }
                    }
                }
                var spawned = SpawnUnit(spawner.OwnerId, kind, sx, sy);
#if DEBUG
                DebugTelemetry?.RecordUnitProduced(spawner.OwnerId, kind);
#endif

                if (kind == UnitKind.Worker)
                {
                    AssignWorkerToBestResource(spawned, GetDesiredGatherTypeForPlayer(spawner.OwnerId), spawner.Xmm, spawner.Ymm);
                }
                else if (IsCombatUnit(kind) && spawner.OwnerId >= 1 && spawner.OwnerId <= MaxPlayers)
                {
                    var auto = _playerAuto[spawner.OwnerId];
                    if (auto.HasRally)
                        IssueMove(spawner.OwnerId, new[] { spawned.Id }, auto.RallyXmm, auto.RallyYmm, attackMove: true);
                    else if (auto.AutoOpsEnabled && auto.AutoJoin)
                    {
                        long sxSum = 0, sySum = 0; int cnt = 0;
                        for (int i = 0; i < _units.Count; i++)
                        {
                            var other = _units[i];
                            if (other.Id != spawned.Id && other.OwnerId == spawner.OwnerId && other.Hp > 0 && IsCombatUnit(other.Kind))
                            { sxSum += other.Xmm; sySum += other.Ymm; cnt++; }
                        }
                        if (cnt > 0)
                            IssueMove(spawner.OwnerId, new[] { spawned.Id }, (int)(sxSum / cnt), (int)(sySum / cnt), attackMove: true);
                    }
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
            targetX = Clamp(targetX, 2_500, MapWidthMm - 2_500);
            targetY = Clamp(targetY, 2_500, MapHeightMm - 2_500);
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
                u.TargetXmm = u.IsFlying ? targetX : gx;
                u.TargetYmm = u.IsFlying ? targetY : gy;
                u.TargetUnitId = -1;
                if (!u.IsFlying)
                {
                    Terrain.FindPath(u.Xmm, u.Ymm, gx, gy, u.Path);
                    u.PathIndex = 0;
                    u.NextRepathTick = 0;
                }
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
                if (u == null || u.OwnerId != playerId || u.Hp <= 0 || IsBuilding(u.Kind) || StarCraftSpecs.IsSubEntity(u.Kind)) continue;
                list.Add(u); sumX += u.Xmm; sumY += u.Ymm;
            }
            if (list.Count == 0) return;

            int cx = (int)(sumX / list.Count);
            int cy = (int)(sumY / list.Count);

            if (mode == 2)
            {
                var b = FindNearestBase(playerId, cx, cy, completedOnly: true) ?? FindBase(playerId);
                if (b == null) return;
                int rx = Clamp(b.Xmm + (cx >= b.Xmm ? 5_000 : -5_000), 3_000, MapWidthMm - 3_000);
                int ry = Clamp(b.Ymm + (cy >= b.Ymm ? 5_000 : -5_000), 3_000, MapHeightMm - 3_000);
                IssueMove(playerId, unitIds, rx, ry, attackMove: false);
                return;
            }

            if (mode == 0) // 산개 (스톰·시즈·스플래시 회피!)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    var u = list[i];
                    long dx = u.Xmm - cx, dy = u.Ymm - cy;
                    int d = IntSqrt(dx * dx + dy * dy);
                    int tx, ty;
                    if (d < 400)
                    {
                        int[,] dirs = { { 1, 0 }, { -1, 0 }, { 0, 1 }, { 0, -1 }, { 1, 1 }, { -1, 1 }, { 1, -1 }, { -1, -1 } };
                        tx = cx + dirs[i % 8, 0] * 8_000;
                        ty = cy + dirs[i % 8, 1] * 8_000;
                    }
                    else
                    {
                        tx = cx + (int)(dx * 9_000 / d);
                        ty = cy + (int)(dy * 9_000 / d);
                    }
                    IssueMove(playerId, new[] { u.Id }, tx, ty, attackMove: false);
                }
            }
        }

        public void IssueSetRally(int playerId, int targetXmm, int targetYmm)
        {
            if (playerId < 1 || playerId > MaxPlayers) return;
            var auto = _playerAuto[playerId];
            auto.HasRally = true;
            auto.RallyXmm = Clamp(targetXmm, 2_500, MapWidthMm - 2_500);
            auto.RallyYmm = Clamp(targetYmm, 2_500, MapHeightMm - 2_500);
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
            if (b.Hp >= b.MaxHp && b.Shield >= b.MaxShield) return;
            const int repairCostA = 30;
            if (!CanAfford(playerId, repairCostA, 0)) return;
            SpendResources(playerId, repairCostA, 0);
            b.Hp = Math.Min(b.MaxHp, b.Hp + 250);
            if (b.MaxShield > 0) b.Shield = Math.Min(b.MaxShield, b.Shield + 150);
        }

        public void IssueAutoConstructAssist(int playerId, int buildingId)
        {
            var b = FindUnit(buildingId);
            if (b == null || b.Hp <= 0 || b.OwnerId != playerId || !b.IsUnderConstruction) return;
            UnitState best = null; long bestD2 = long.MaxValue;
            for (int i = 0; i < _units.Count; i++)
            {
                var u = _units[i];
                if (u.OwnerId != playerId || u.Hp <= 0 || u.Kind != UnitKind.Worker) continue;
                if (u.Order == UnitOrder.Construct && u.TargetUnitId == buildingId) continue;
                long dx = u.Xmm - b.Xmm, dy = u.Ymm - b.Ymm;
                long d2 = dx * dx + dy * dy;
                if (d2 < bestD2 || (d2 == bestD2 && best != null && u.Id < best.Id)) { bestD2 = d2; best = u; }
            }
            if (best != null) IssueConstructAssist(playerId, new[] { best.Id }, buildingId);
        }

        public void IssueToggleBuildingAutoProd(int playerId, int buildingId)
        {
            var b = FindUnit(buildingId);
            if (b == null || b.Hp <= 0 || b.OwnerId != playerId || !IsBuilding(b.Kind)) return;
            b.AutoProductionDisabled = !b.AutoProductionDisabled;
        }

        public void IssueResearchAction(int playerId, byte[] payload)
        {
            if (_winnerPlayerId != 0 || playerId < 1 || playerId > MaxPlayers || payload == null || payload.Length < 2) return;
            var a = _playerAuto[playerId];
            byte action = payload[0];
            if (action == 1) { if (a.ResearchQueue.Count > 0) a.ResearchQueue.RemoveAt(a.ResearchQueue.Count - 1); return; }
            if (action == 2) { a.ResearchQueue.Clear(); return; }

            int kindInt = Clamp(payload[1], 0, 3);
            var kind = (ResearchKind)kindInt;
            int curLv = a.GetResearchLevel(kind);
            if (curLv >= 3 || a.ActiveResearchKind == kindInt || a.ResearchQueue.Contains(kindInt)) return;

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
            if (a.ResearchQueue.Count < 3) a.ResearchQueue.Add(kindInt);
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

        /// <summary>v4.0 동적 N각형 방사 도형 조합 비율 설정 (최대 8종 병종 지원).</summary>
        public void IssueSetRadialMix(int playerId, byte[] payload)
        {
            if (playerId < 1 || playerId > MaxPlayers || payload == null || payload.Length < 4) return;
            var a = _playerAuto[playerId];
            a.AutoOpsEnabled = payload[0] != 0;
            a.AutoJoin = payload[1] != 0;
            int count = Math.Min(StarCraftSpecs.MaxMixSlots, (int)payload[2]);
            for (int i = 0; i < count && 3 + i < payload.Length; i++)
                a.TargetMixPct[i] = Clamp(payload[3 + i], 0, 100);
            a.GatherPolicy = AutoGatherPolicy.Auto;
            a.SaveMode = false;
            a.AutoWorker = true;
        }

        public void IssueCancelPlannedBuild(int playerId, byte index)
        {
            if (playerId < 1 || playerId > MaxPlayers) return;
            var plans = _playerAuto[playerId].PlannedBuilds;
            if (index == 255) plans.Clear();
            else if (index < plans.Count) plans.RemoveAt(index);
        }

        /// <summary>완공된 생산 건물 기준 해금 병종 비트마스크 (bit i = 종족 로스터 i번 유닛 해금).</summary>
        public int GetUnlockedCombatMask(int playerId)
        {
            if (playerId < 1 || playerId > MaxPlayers) return 0;
            bool hasBks = false, hasFac = false, hasAir = false;
            for (int i = 0; i < _units.Count; i++)
            {
                var u = _units[i];
                if (u.OwnerId != playerId || u.Hp <= 0 || u.IsUnderConstruction) continue;
                if (u.Kind == UnitKind.Barracks) hasBks = true;
                else if (u.Kind == UnitKind.Factory) hasFac = true;
                else if (u.Kind == UnitKind.Starport) hasAir = true;
                if (hasBks && hasFac && hasAir) break;
            }

            var roster = StarCraftSpecs.GetRaceCombatUnits(_playerAuto[playerId].Race);
            int mask = 0;
            for (int i = 0; i < roster.Length; i++)
            {
                var prod = StarCraftSpecs.GetSpec(roster[i]).ProducerBuilding;
                if ((prod == UnitKind.Barracks && hasBks) || (prod == UnitKind.Factory && hasFac) || (prod == UnitKind.Starport && hasAir))
                    mask |= (1 << i);
            }
            return mask;
        }

        public void GetEffectiveMixPct(int playerId, int[] outPcts)
        {
            Array.Clear(outPcts, 0, outPcts.Length);
            if (playerId < 1 || playerId > MaxPlayers) return;
            var a = _playerAuto[playerId];
            var roster = StarCraftSpecs.GetRaceCombatUnits(a.Race);
            int mask = GetUnlockedCombatMask(playerId);

            int unlockedCount = 0;
            int lastUnlocked = -1;
            int sum = 0;
            for (int i = 0; i < roster.Length && i < outPcts.Length; i++)
            {
                if ((mask & (1 << i)) == 0) continue;
                unlockedCount++;
                lastUnlocked = i;
                sum += a.TargetMixPct[i];
            }
            if (unlockedCount == 0) return;
            if (unlockedCount == 1) { outPcts[lastUnlocked] = 100; return; }
            if (sum <= 0) return;

            int assigned = 0;
            int lastPositive = -1;
            for (int i = 0; i < roster.Length && i < outPcts.Length; i++)
            {
                if ((mask & (1 << i)) == 0) continue;
                int p = a.TargetMixPct[i] * 100 / sum;
                outPcts[i] = p;
                assigned += p;
                if (a.TargetMixPct[i] > 0) lastPositive = i;
            }
            int rem = 100 - assigned;
            if (rem != 0 && lastPositive >= 0) outPcts[lastPositive] += rem;
        }

        public bool TryGetMostDeficitCombatKind(int playerId, out UnitKind kind)
        {
            kind = UnitKind.Marine;
            if (playerId < 1 || playerId > MaxPlayers) return false;
            var roster = StarCraftSpecs.GetRaceCombatUnits(_playerAuto[playerId].Race);
            GetEffectiveMixPct(playerId, _mixScratch);

            int totalP = 0;
            int totalUnits = 0;
            for (int i = 0; i < roster.Length; i++)
            {
                totalP += _mixScratch[i];
                if (_mixScratch[i] > 0) totalUnits += CountUnitsOfKindIncludingQueued(playerId, roster[i]);
            }
            if (totalP <= 0) return false;
            int denom = Math.Max(1, totalUnits);

            int bestIdx = -1;
            int bestDef = int.MinValue;
            for (int i = 0; i < roster.Length; i++)
            {
                if (_mixScratch[i] <= 0) continue;
                int c = CountUnitsOfKindIncludingQueued(playerId, roster[i]);
                int def = _mixScratch[i] * denom - c * 100;
                if (bestIdx < 0 || def > bestDef) { bestDef = def; bestIdx = i; }
            }
            if (bestIdx < 0) return false;
            kind = roster[bestIdx];
            return true;
        }

        public bool HasRemainingResource(ResourceType type)
        {
            for (int i = 0; i < _resourceNodes.Count; i++)
                if (_resourceNodes[i].Remaining > 0 && _resourceNodes[i].Type == type)
                    return true;
            return false;
        }

        /// <summary>
        /// 목표 조합 그래프에서 생산 건물이 유휴 상태인 1순위 부족 병종이 아직 자원 부족일 때,
        /// 싼 유닛이 자원을 가로채지 못하도록 보호하는 자동 저축선(reserveA, reserveB)을 계산합니다.
        /// </summary>
        public bool TryGetAutoSaveTarget(int playerId, out UnitKind saveKind, out int reserveA, out int reserveB)
        {
            saveKind = UnitKind.Marine;
            reserveA = 0;
            reserveB = 0;
            if (playerId < 1 || playerId > MaxPlayers) return false;
            var a = _playerAuto[playerId];
            if (!a.AutoOpsEnabled || a.SaveMode || a.HasActiveReservation) return false;
            if (CountUnitsIncludingQueued(playerId) >= MaxUnitsPerPlayer) return false;

            var roster = StarCraftSpecs.GetRaceCombatUnits(a.Race);
            GetEffectiveMixPct(playerId, _mixScratch);

            int total = 0;
            for (int i = 0; i < roster.Length; i++)
                if (_mixScratch[i] > 0) total += CountUnitsOfKindIncludingQueued(playerId, roster[i]);
            int denom = Math.Max(1, total);

            int topIdx = -1;
            int topDef = int.MinValue;
            for (int k = 0; k < roster.Length; k++)
            {
                if (_mixScratch[k] <= 0) continue;
                var prod = StarCraftSpecs.GetSpec(roster[k]).ProducerBuilding;
                if (!HasIdleAutoProducer(playerId, prod)) continue;
                int c = CountUnitsOfKindIncludingQueued(playerId, roster[k]);
                int def = _mixScratch[k] * denom - c * 100;
                if (topIdx < 0 || def > topDef) { topDef = def; topIdx = k; }
            }
            if (topIdx < 0) return false;

            var topUnit = roster[topIdx];
            GetUnitCost(topUnit, out int cA, out int cB);
            int resA = GetResourceA(playerId);
            int resB = GetResourceB(playerId);
            if (resA >= cA && resB >= cB) return false; // 이미 생산 가능 (저축 불필요)

            // 데드락 방지: 부족한 자원이 맵에 남아 있고 일꾼이 있을 때만 저축선 발동
            if (CountUnitsOfKind(playerId, UnitKind.Worker) <= 0) return false;
            if (resA < cA && !HasRemainingResource(ResourceType.TypeA)) return false;
            if (resB < cB && !HasRemainingResource(ResourceType.TypeB)) return false;

            saveKind = topUnit;
            reserveA = cA;
            reserveB = cB;
            return true;
        }

        public int GetAutoGatherRatioAPct(int playerId)
        {
            if (playerId < 1 || playerId > MaxPlayers) return 100;
            var a = _playerAuto[playerId];
            var roster = StarCraftSpecs.GetRaceCombatUnits(a.Race);
            GetEffectiveMixPct(playerId, _mixScratch);

            int sumA = 0, sumB = 0;
            for (int i = 0; i < roster.Length; i++)
            {
                if (_mixScratch[i] <= 0) continue;
                ref readonly var sp = ref StarCraftSpecs.GetSpec(roster[i]);
                sumA += _mixScratch[i] * sp.CostA;
                sumB += _mixScratch[i] * sp.CostB;
            }

            if (a.PlannedBuilds.Count > 0)
            {
                GetUnitCost(a.PlannedBuilds[0].Kind, out int cA, out int cB);
                if (cB > GetResourceB(playerId)) { sumA += Math.Max(1000, cA * 40); sumB += cB * 120; }
            }
            else if (a.ActiveResearchKind < 0 && a.ResearchQueue.Count > 0)
            {
                var rk = (ResearchKind)a.ResearchQueue[0];
                int nextLv = a.GetResearchLevel(rk) + 1;
                if (nextLv <= 3)
                {
                    GetResearchInfo(rk, nextLv, out int cA, out int cB, out _);
                    if (cB > GetResourceB(playerId)) { sumA += Math.Max(1000, cA * 40); sumB += cB * 120; }
                }
            }
            else if (TryGetAutoSaveTarget(playerId, out _, out int svA, out int svB))
            {
                int curA = GetResourceA(playerId);
                int curB = GetResourceB(playerId);
                if (svB > curB && curA >= svA) sumB += svB * 90;
                else if (svA > curA && curB >= svB) sumA += svA * 90;
            }

            if (sumB <= 0) return 100;
            if (sumA <= 0) return 30;
            return Clamp(sumA * 100 / Math.Max(1, sumA + sumB), 32, 86);
        }

        private ResourceType GetDesiredGatherTypeForPlayer(int playerId)
        {
            int aWorkers = CountWorkersByResourceType(playerId, ResourceType.TypeA);
            int bWorkers = CountWorkersByResourceType(playerId, ResourceType.TypeB);
            int total = aWorkers + bWorkers + 1;

            int targetAPct = 68;
            if (playerId >= 1 && playerId <= MaxPlayers)
            {
                var auto = _playerAuto[playerId];
                switch (auto.GatherPolicy)
                {
                    case AutoGatherPolicy.FocusA: targetAPct = 80; break;
                    case AutoGatherPolicy.Balanced: targetAPct = 50; break;
                    case AutoGatherPolicy.FocusB: targetAPct = 32; break;
                    default:
                        if (auto.AutoOpsEnabled) targetAPct = GetAutoGatherRatioAPct(playerId);
                        break;
                }
            }
            return (aWorkers * 100 / total) < targetAPct ? ResourceType.TypeA : ResourceType.TypeB;
        }

        private void UpdateResearchAndAutoOps(int tick)
        {
            int players = Clamp(ActivePlayerCount, 2, MaxPlayers);
            for (int p = 1; p <= players; p++)
            {
                var a = _playerAuto[p];

                // 1) 연구 진행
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
                    if (curLv >= 3) a.ResearchQueue.RemoveAt(0);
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

                // 2) v4.0 자동 일꾼 생성 (스타 Fastest 일꾼 생산속도: 본진당 13.5초마다 무료 1기, 본진당 최대 10기 · 총 26기, 덜 포화된 멀티 본진 우선 스폰!)
                if (a.AutoOpsEnabled)
                {
                    int completedBases = CountUnitsOfKind(p, UnitKind.Base, completedOnly: true);
                    int targetWorkers = Math.Min(MaxWorkersPerPlayer, completedBases * 10);
                    int curWorkers = CountUnitsOfKind(p, UnitKind.Worker);
                    if (completedBases > 0 && curWorkers < targetWorkers && CountUnits(p) < MaxUnitsPerPlayer)
                    {
                        a.FreeWorkerSpawnTimer += completedBases;
                        const int freeSpawnTicks = 270; // 13.5초 (스타 SCV/프로브 Fastest 속도)
                        if (a.FreeWorkerSpawnTimer >= freeSpawnTicks)
                        {
                            a.FreeWorkerSpawnTimer -= freeSpawnTicks;
                            var spawnBase = FindLeastSaturatedBase(p) ?? FindBase(p);
                            if (spawnBase != null)
                            {
                                int dirX = spawnBase.Xmm < MapWidthMm / 2 ? 1 : -1;
                                int dirY = spawnBase.Ymm < MapHeightMm / 2 ? 1 : -1;
                                var spawnedW = SpawnUnit(p, UnitKind.Worker, spawnBase.Xmm + dirX * 3_500, spawnBase.Ymm + dirY * 1_800);
                                AssignWorkerToBestResource(spawnedW, GetDesiredGatherTypeForPlayer(p), spawnBase.Xmm, spawnBase.Ymm);
                            }
                        }
                    }
                    else a.FreeWorkerSpawnTimer = 0;
                }

                // 3) 예약 건설(청사진) 자동 착공
                if (a.PlannedBuilds.Count > 0)
                {
                    var plan = a.PlannedBuilds[0];
                    if (!CanPlaceBuilding(plan.Kind, plan.Xmm, plan.Ymm))
                        a.PlannedBuilds.RemoveAt(0);
                    else if (CanAfford(p, plan.Kind))
                    {
                        a.PlannedBuilds.RemoveAt(0);
                        IssueBuild(p, Array.Empty<int>(), (int)plan.Kind, plan.Xmm, plan.Ymm);
                    }
                }

                // 4) 자동 채집/자동 생산 정책 (0.5초마다)
                if (!a.AutoOpsEnabled || tick % 10 != 0) continue;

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

                if (a.SaveMode || a.HasActiveReservation || CountUnitsIncludingQueued(p) >= MaxUnitsPerPlayer) continue;
                TryAutoTrainCombatByMix(p, a);
            }
        }

        private void TryAutoTrainCombatByMix(int playerId, PlayerAutoState a)
        {
            var roster = StarCraftSpecs.GetRaceCombatUnits(a.Race);
            GetEffectiveMixPct(playerId, _mixScratch);

            int sumP = 0;
            for (int i = 0; i < roster.Length; i++) sumP += _mixScratch[i];
            if (sumP <= 0) return;

            int[] counts = new int[roster.Length];
            for (int i = 0; i < roster.Length; i++)
                if (_mixScratch[i] > 0) counts[i] = CountUnitsOfKindIncludingQueued(playerId, roster[i]);

            for (int step = 0; step < 3; step++)
            {
                int total = 0;
                for (int i = 0; i < roster.Length; i++) total += counts[i];
                int denom = Math.Max(1, total);

                // 1) 생산 건물이 유휴 상태인 최우선(1순위) 부족 병종 탐색 (자원 여부 무관!)
                int topIdleIdx = -1;
                int topIdleDef = int.MinValue;
                for (int k = 0; k < roster.Length; k++)
                {
                    if (_mixScratch[k] <= 0) continue;
                    var prod = StarCraftSpecs.GetSpec(roster[k]).ProducerBuilding;
                    if (!HasIdleAutoProducer(playerId, prod)) continue;
                    int def = _mixScratch[k] * denom - counts[k] * 100;
                    if (topIdleIdx < 0 || def > topIdleDef) { topIdleDef = def; topIdleIdx = k; }
                }
                if (topIdleIdx < 0) break;

                var topUnit = roster[topIdleIdx];
                GetUnitCost(topUnit, out int topA, out int topB);
                int curA = GetResourceA(playerId);
                int curB = GetResourceB(playerId);

                // 1순위 병종을 바로 살 수 있으면 즉시 생산!
                if (curA >= topA && curB >= topB)
                {
                    if (TryAutoTrainOneFromIdleBuilding(playerId, topUnit, StarCraftSpecs.GetSpec(topUnit).ProducerBuilding))
                        counts[topIdleIdx]++;
                    else break;
                    continue;
                }

                // 2) 1순위 고가 병종(캐리어·배틀·탱크·리버 등) 자원 부족 시 → 자동 저축선(reserveA, reserveB) 설정!
                //    저축선 미만에서는 싼 유닛이 자원을 가로채지 못하며, 저축선을 초과한 잉여 자원으로만 보조 생산 허용
                bool canEverSave = CountUnitsOfKind(playerId, UnitKind.Worker) > 0
                    && (curA >= topA || HasRemainingResource(ResourceType.TypeA))
                    && (curB >= topB || HasRemainingResource(ResourceType.TypeB));
                int reserveA = canEverSave ? topA : 0;
                int reserveB = canEverSave ? topB : 0;

                int bestIdx = -1;
                int bestDef = int.MinValue;
                for (int k = 0; k < roster.Length; k++)
                {
                    if (k == topIdleIdx || _mixScratch[k] <= 0) continue;
                    var prod = StarCraftSpecs.GetSpec(roster[k]).ProducerBuilding;
                    if (!HasIdleAutoProducer(playerId, prod)) continue;
                    GetUnitCost(roster[k], out int cA, out int cB);
                    if (curA < cA || curB < cB) continue;
                    // 저축선 보호: 지출 후에도 1순위 병종의 저축선 이상이 남거나(또는 해당 자원을 안 쓰는 경우)만 허용!
                    if (cA > 0 && curA - cA < reserveA) continue;
                    if (cB > 0 && curB - cB < reserveB) continue;
                    int def = _mixScratch[k] * denom - counts[k] * 100;
                    if (bestIdx < 0 || def > bestDef) { bestDef = def; bestIdx = k; }
                }
                if (bestIdx < 0) break;
                var uk = roster[bestIdx];
                if (TryAutoTrainOneFromIdleBuilding(playerId, uk, StarCraftSpecs.GetSpec(uk).ProducerBuilding))
                    counts[bestIdx]++;
                else break;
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
                if (u.OwnerId != playerId || u.Hp <= 0 || u.Kind != producerKind || u.IsUnderConstruction || u.AutoProductionDisabled || u.TrainQueue.Count > 0) continue;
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
                if (tick - _recentEffects[i].SpawnTick > 5) _recentEffects.RemoveAt(i);
            for (int i = _recentWorkEffects.Count - 1; i >= 0; i--)
                if (tick - _recentWorkEffects[i].SpawnTick > 3) _recentWorkEffects.RemoveAt(i);

            if (_winnerPlayerId != 0) return;

            // 0) 내장 결정론 AI (로컬 8인 FFA의 P3..P8 등) — 양 클라 동일 틱 동일 실행!
            if (SimAiPlayerMask != 0 && tick >= 15 && tick % 15 == 0)
            {
                int players = Clamp(ActivePlayerCount, 2, MaxPlayers);
                for (int pid = 1; pid <= players; pid++)
                {
                    if ((SimAiPlayerMask & (1 << pid)) == 0) continue;
                    if (FindBase(pid) == null) continue;
                    PlaytestAiController.Decide(this, pid, tick, ref _simAiTrainIndex[pid], ref _simAiWaveCounter[pid], new PlaytestAiController.DirectSink(this, pid));
                }
            }

            // 1) 자원 독점 점유 무결성 & 연구·자동 운영
            ValidateResourceOccupancy();
            UpdateResearchAndAutoOps(tick);

            // 2) 이전 위치·회전 저장 · 쿨다운 · 쉴드/에너지/저그 재생 · 스팀/모프/플레이그 틱
            UpdateUnitPassiveTimers(tick);
            UpdateCloakingAndDetection();

            // 2.5) 생산 건물 훈련 큐 진행
            int preSpawnCount = _units.Count;
            for (int i = 0; i < preSpawnCount; i++)
            {
                var b = _units[i];
                if (b.Hp <= 0 || b.IsUnderConstruction || b.TrainQueue.Count == 0) continue;
                UpdateBuildingProduction(b);
            }

            // 3) 유닛·건물·서브엔티티 행동
            int activeCount = _units.Count;
            for (int i = 0; i < activeCount; i++)
                _units[i].ThrustedThisTick = false;

            for (int i = 0; i < activeCount; i++)
            {
                var u = _units[i];
                if (u.Hp <= 0 || u.IsUnderConstruction) continue;
                if (u.Kind == UnitKind.Barracks || u.Kind == UnitKind.Starport || u.Kind == UnitKind.Factory || u.Kind == UnitKind.Base) continue;

                // 변신 중(시즈/버로우) 또는 락다운/마엘스트롬/스테이시스 상태면 행동 불가
                if (u.MorphTicksLeft > 0 || u.LockdownTicksLeft > 0 || u.StasisTicksLeft > 0) continue;

                // 서브 엔티티 전용 로직
                if (u.Kind == UnitKind.SpiderMine) { UpdateSpiderMine(u, tick); continue; }
                if (u.Kind == UnitKind.Interceptor) { UpdateInterceptor(u, tick); continue; }

                // 일꾼 경제·건설
                if (u.Kind == UnitKind.Worker)
                {
                    if (u.Order == UnitOrder.Gather) { UpdateWorkerGather(u, tick); continue; }
                    if (u.Order == UnitOrder.ReturnResource) { UpdateWorkerReturn(u, tick); continue; }
                    if (u.Order == UnitOrder.Construct) { UpdateWorkerConstruct(u, tick); continue; }
                }

                // 캐리어 인터셉터 자동 보충 & 출격
                if (u.Kind == UnitKind.Carrier)
                    UpdateCarrierLogic(u, tick);

                // 메딕 자동 힐링
                if (u.Kind == UnitKind.Medic)
                {
                    if (TryUpdateMedicHeal(u, tick)) continue;
                }

                // 이동 명령 (단순 Move)
                if (u.Order == UnitOrder.Move)
                {
                    if (u.IsSieged || u.IsBurrowed) continue;
                    bool arrived = MoveOrderStep(u, tick);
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

                // 집중 공격 명령
                if (u.Order == UnitOrder.AttackUnit)
                {
                    var target = FindUnit(u.TargetUnitId);
                    if (target == null || target.Hp <= 0 || !CanAttackTarget(u, target))
                    {
                        u.Order = UnitOrder.Idle;
                        u.TargetUnitId = -1;
                        u.Path.Clear();
                    }
                    else
                    {
                        TryAutoCombatGimmick(u, target, tick);
                        if (u.MorphTicksLeft > 0) continue;
                        if (IsInAttackRange(u, target))
                            TryAttack(u, target, tick);
                        else if (!IsBuilding(u.Kind) && !u.IsSieged && !u.IsBurrowed)
                            ChaseTarget(u, target.Xmm, target.Ymm, tick);
                    }
                    continue;
                }

                // 마법 유닛 자동 시전 (스톰 / 플레이그 / 야마토)
                if (TryAutoCastSpell(u, tick)) continue;

                // 포탑 및 전투 유닛 자동 색적·교전
                bool isStaticDefense = u.Kind == UnitKind.Turret;
                if (isStaticDefense && u.AutoProductionDisabled) continue;
                bool isHold = u.Order == UnitOrder.HoldPosition || u.IsSieged || u.IsBurrowed;
                bool isPassive = !isStaticDefense && u.Stance == UnitStance.Passive;
                bool isDefensive = !isStaticDefense && u.Stance == UnitStance.Defensive;

                int effRange = GetEffectiveMaxRangeMm(u);
                int scanRange = isStaticDefense
                    ? (effRange + 1_500)
                    : (isHold || isDefensive
                        ? effRange + 1_200
                        : (u.Kind == UnitKind.Worker ? 5_000 : Math.Max(effRange + 6_500, 13_500)));

                var enemy = (isPassive || !HasAnyWeapon(u)) ? null : FindNearestAttackableEnemy(u, scanRange);
                if (enemy != null)
                {
                    TryAutoCombatGimmick(u, enemy, tick);
                    if (u.MorphTicksLeft > 0) continue;

                    if (IsInAttackRange(u, enemy))
                        TryAttack(u, enemy, tick);
                    else if (!isStaticDefense && !isHold && !isDefensive)
                        ChaseTarget(u, enemy.Xmm, enemy.Ymm, tick);
                }
                else if (u.Order == UnitOrder.AttackMove || u.Order == UnitOrder.Patrol)
                {
                    // 적이 사라졌는데 시즈/버로우 상태면 자동 해제 후 전진!
                    if ((u.IsSieged || u.IsBurrowed) && u.MorphTicksLeft <= 0)
                    {
                        u.MorphTicksLeft = StarCraftSpecs.MorphDurationTicks;
                        continue;
                    }
                    bool arrived = MoveOrderStep(u, tick);
                    if (arrived)
                    {
                        if (u.Order == UnitOrder.Patrol)
                        {
                            int tmpX = u.TargetXmm, tmpY = u.TargetYmm;
                            u.TargetXmm = u.PatrolAnchorXmm; u.TargetYmm = u.PatrolAnchorYmm;
                            u.PatrolAnchorXmm = tmpX; u.PatrolAnchorYmm = tmpY;
                            if (!u.IsFlying) { Terrain.FindPath(u.Xmm, u.Ymm, u.TargetXmm, u.TargetYmm, u.Path); u.PathIndex = 0; u.NextRepathTick = tick + 15; }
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

            // 3.2) 감가속·관성 활주 (이동/추진하지 않은 고속 기계·공중 유닛의 부드러운 제동)
            for (int i = 0; i < _units.Count; i++)
            {
                var u = _units[i];
                if (u.Hp <= 0 || u.ThrustedThisTick || (u.VelXmm == 0 && u.VelYmm == 0)) continue;
                if (u.StasisTicksLeft > 0 || u.LockdownTicksLeft > 0) { u.VelXmm = 0; u.VelYmm = 0; continue; }
                ApplyInertiaCoast(u);
            }

            // 3.5) 투사체 & 광역 마법 장판(스톰/플레이그) 업데이트
            UpdateProjectiles(tick);
            UpdateSpellZones(tick);

            // 4) 고속 공간 분할 유닛 분리 (지상·공중 레이어 분리!)
            ApplySeparation();

            // 5) 사망 유닛 정리 & 최후 생존자 승패 판정 (8인 FFA)
            for (int i = _units.Count - 1; i >= 0; i--)
            {
                if (_units[i].Hp <= 0)
                {
                    var dead = _units[i];
                    ReleaseWorkerResourceLock(dead);
                    if (IsBuilding(dead.Kind))
                        Terrain.SetBuildingBlocked(dead.Xmm, dead.Ymm, dead.RadiusMm, false);
                    // 캐리어 사망 시 소속 인터셉터 동반 파괴
                    if (dead.Kind == UnitKind.Carrier)
                    {
                        for (int k = 0; k < _units.Count; k++)
                            if (_units[k].Kind == UnitKind.Interceptor && _units[k].ParentUnitId == dead.Id)
                                _units[k].Hp = 0;
                    }
                    _units.RemoveAt(i);
                }
            }

            if (!DisableVictoryCheck)
            {
                int firstAliveOwner = -1;
                bool multipleHostileSides = false;
                for (int i = 0; i < _units.Count; i++)
                {
                    var u = _units[i];
                    if (u.Kind != UnitKind.Base || u.Hp <= 0) continue;
                    if (firstAliveOwner < 0) firstAliveOwner = u.OwnerId;
                    else if (IsEnemy(firstAliveOwner, u.OwnerId)) { multipleHostileSides = true; break; }
                }

                if (firstAliveOwner < 0) _winnerPlayerId = -1;
                else if (!multipleHostileSides) _winnerPlayerId = firstAliveOwner;
            }

            // 6) 전장의 안개 (Fog of War) 5Hz 결정론 갱신 (128x128 2m 그리드 · 고지대 시야 규칙)
            if (tick % 4 == 0)
                FogOfWar.UpdateAll(this);
        }

        private bool MoveOrderStep(UnitState u, int tick)
        {
            if (u.IsFlying)
                return MoveFlyingStep(u, u.TargetXmm, u.TargetYmm);

            if (u.UseFlowField)
                return FollowFlowFieldOrDirect(u, tick);

            if (u.PathIndex >= u.Path.Count && tick >= u.NextRepathTick && !HasClearLine(u.Xmm, u.Ymm, u.TargetXmm, u.TargetYmm, u.RadiusMm))
            {
                Terrain.FindPath(u.Xmm, u.Ymm, u.TargetXmm, u.TargetYmm, u.Path);
                u.PathIndex = 0;
                u.NextRepathTick = tick + 20;
            }
            return FollowPathOrDirect(u, u.TargetXmm, u.TargetYmm, tick);
        }

        private void ChaseTarget(UnitState u, int targetXmm, int targetYmm, int tick)
        {
            if (u.IsFlying) MoveFlyingStep(u, targetXmm, targetYmm);
            else ChaseWithPathfinding(u, targetXmm, targetYmm, tick);
        }

        /// <summary>
        /// 고속 기계 병기(벌처·전투기) 및 공중 유닛용 100% 정수 결정론 가감속·관성·회전 반경 프로파일.
        /// (accelPct: 가속 응답%, decelPct: 제동 감쇠%, turnBlendPct: 급선회 관성 블렌드%)
        /// </summary>
        private static bool GetInertiaProfile(UnitKind kind, bool isFlying, out int accelPct, out int decelPct, out int turnBlendPct)
        {
            switch (kind)
            {
                case UnitKind.Vulture:
                    accelPct = 30; decelPct = 24; turnBlendPct = 28; return true; // 고속 호버바이크 드리프트
                case UnitKind.SiegeTank:
                    accelPct = 22; decelPct = 34; turnBlendPct = 26; return true; // 중전차 묵직한 가속·궤도 제동
                case UnitKind.Reaver:
                    accelPct = 20; decelPct = 36; turnBlendPct = 24; return true; // 거대 중장갑 캐터필러 무게감
                case UnitKind.Ultralisk:
                    accelPct = 24; decelPct = 30; turnBlendPct = 28; return true; // 거대 괴수 돌진 관성
                case UnitKind.Goliath:
                    accelPct = 32; decelPct = 36; turnBlendPct = 34; return true; // 이족 보행 기계 무게감
                case UnitKind.Wraith:
                case UnitKind.Valkyrie:
                case UnitKind.Corsair:
                case UnitKind.Scout:
                    accelPct = 28; decelPct = 22; turnBlendPct = 24; return true; // 고속 공중 전투기 회전 반경
                case UnitKind.Interceptor:
                    accelPct = 38; decelPct = 28; turnBlendPct = 32; return true; // 초고속 선회 드론
                case UnitKind.Battlecruiser:
                case UnitKind.Carrier:
                case UnitKind.Arbiter:
                case UnitKind.ScienceVessel:
                    accelPct = 14; decelPct = 12; turnBlendPct = 15; return true; // 대형 함선 웅장하고 묵직한 관성
                case UnitKind.Mutalisk:
                case UnitKind.Queen:
                case UnitKind.Scourge:
                    accelPct = 34; decelPct = 26; turnBlendPct = 34; return true; // 민첩한 공중 유기체 관성
                default:
                    if (isFlying)
                    {
                        accelPct = 20; decelPct = 18; turnBlendPct = 20; return true; // 가디언·디바우러·옵저버·오버로드
                    }
                    accelPct = 100; decelPct = 100; turnBlendPct = 100;
                    return false;
            }
        }

        private void ApplyInertiaCoast(UnitState u)
        {
            if (!GetInertiaProfile(u.Kind, u.IsFlying, out _, out int decelPct, out _))
            {
                u.VelXmm = 0; u.VelYmm = 0;
                return;
            }
            int keep = 100 - decelPct;
            u.VelXmm = u.VelXmm * keep / 100;
            u.VelYmm = u.VelYmm * keep / 100;
            if (Math.Abs(u.VelXmm) < 14 && Math.Abs(u.VelYmm) < 14)
            {
                u.VelXmm = 0; u.VelYmm = 0;
                return;
            }
            if (u.IsFlying)
            {
                u.Xmm = Clamp(u.Xmm + u.VelXmm, 2_000, MapWidthMm - 2_000);
                u.Ymm = Clamp(u.Ymm + u.VelYmm, 2_000, MapHeightMm - 2_000);
            }
            else if (!TryCommitStep(u, u.Xmm + u.VelXmm, u.Ymm + u.VelYmm))
            {
                u.VelXmm = 0; u.VelYmm = 0;
            }
        }

        private bool MoveFlyingStep(UnitState u, int tx, int ty)
        {
            int spd = GetEffectiveSpeedPerTick(u);
            if (spd <= 0) return true;
            u.ThrustedThisTick = true;

            long dx = tx - u.Xmm, dy = ty - u.Ymm;
            long d2 = dx * dx + dy * dy;
            int arriveR = Math.Max(spd, 650);
            if (d2 <= (long)arriveR * arriveR)
            {
                // 도착 시 부드러운 관성 감속(ThrustedThisTick=false로 코스팅 위임)
                u.ThrustedThisTick = false;
                return true;
            }

            int d = IntSqrt(d2);
            if (d <= 0) return true;

            GetInertiaProfile(u.Kind, true, out int accelPct, out _, out int turnBlendPct);

            // 도착점 근접 시 감속 (제동 거리 = 최고속도 × 3틱)
            int brakeDist = spd * 3;
            int desiredSpd = d < brakeDist ? Math.Max(spd / 3, spd * d / brakeDist) : spd;
            int desVx = (int)(dx * desiredSpd / d);
            int desVy = (int)(dy * desiredSpd / d);

            // 급선회(현재 속도와 목표 방향의 내적이 작음)일수록 회전 반경이 살아나도록 turnBlendPct 적용
            long dot = (long)u.VelXmm * desVx + (long)u.VelYmm * desVy;
            int blend = dot < (long)spd * spd / 2 ? turnBlendPct : accelPct;
            int nvx = u.VelXmm + (desVx - u.VelXmm) * blend / 100;
            int nvy = u.VelYmm + (desVy - u.VelYmm) * blend / 100;

            long nv2 = (long)nvx * nvx + (long)nvy * nvy;
            if (nv2 > (long)spd * spd)
            {
                int nvLen = IntSqrt(nv2);
                nvx = (int)((long)nvx * spd / nvLen);
                nvy = (int)((long)nvy * spd / nvLen);
            }

            u.VelXmm = nvx;
            u.VelYmm = nvy;
            if (nv2 > 400) TurnTowards(u, nvx, nvy);
            else TurnTowards(u, dx, dy);

            u.Xmm = Clamp(u.Xmm + nvx, 2_000, MapWidthMm - 2_000);
            u.Ymm = Clamp(u.Ymm + nvy, 2_000, MapHeightMm - 2_000);
            return false;
        }

        private int GetEffectiveSpeedPerTick(UnitState u)
        {
            int spd = u.SpeedPerTickMm;
            if (u.StimTicksLeft > 0) spd = spd * 135 / 100;
            if (u.EnsnareTicksLeft > 0) spd = spd * 55 / 100;
            return spd;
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
                if (node == null) { u.Order = UnitOrder.Idle; u.TargetResourceId = -1; return; }
                u.TargetResourceId = node.Id;
                u.DesiredResourceType = node.Type;
                u.GatherWorkTicks = 0;
                u.StuckTicks = 0;
                Terrain.FindPath(u.Xmm, u.Ymm, node.Xmm, node.Ymm, u.Path);
                u.PathIndex = 0;
                u.NextRepathTick = tick + 20;
            }

            if (node.OccupiedByUnitId >= 0 && node.OccupiedByUnitId != u.Id)
            {
                int curRem = GetNodeRemainingWorkTicks(node);
                var alt = FindBestResourceNode(node.Xmm, node.Ymm, node.Type, 400_000, u.OwnerId, u.Id, clusterLimitMm: 28_000);
                if (alt != null && alt.Id != node.Id)
                {
                    bool altIsFree = alt.OccupiedByUnitId < 0 || alt.OccupiedByUnitId == u.Id;
                    int altRem = altIsFree ? 0 : GetNodeRemainingWorkTicks(alt);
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

                if (node.OccupiedByUnitId >= 0 && node.OccupiedByUnitId != u.Id)
                {
                    long wdx = node.Xmm - u.Xmm, wdy = node.Ymm - u.Ymm;
                    long waitReach = u.RadiusMm + 3_300;
                    if (wdx * wdx + wdy * wdy <= waitReach * waitReach)
                    {
                        u.IsWaitingForResource = true;
                        TurnTowards(u, wdx, wdy);
                        u.StuckTicks = 0; u.ProgressTicks = 0;
                        u.ProgressAnchorXmm = u.Xmm; u.ProgressAnchorYmm = u.Ymm;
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
            long dx = node.Xmm - u.Xmm, dy = node.Ymm - u.Ymm;
            long reach = u.RadiusMm + 2_550;
            if (dx * dx + dy * dy <= reach * reach)
            {
                node.OccupiedByUnitId = u.Id;
                TurnTowards(u, dx, dy);
                u.StuckTicks = 0; u.ProgressTicks = 0;
                u.ProgressAnchorXmm = u.Xmm; u.ProgressAnchorYmm = u.Ymm;
                int gatherTotal = GetGatherDurationTicks(node.Type, u.OwnerId);
                u.GatherTotalTicks = gatherTotal;
                u.GatherWorkTicks++;

                if (tick % 3 == 0)
                {
                    _recentWorkEffects.Add(new WorkEffect
                    {
                        FromXmm = u.Xmm, FromYmm = u.Ymm, ToXmm = node.Xmm, ToYmm = node.Ymm,
                        IsBuild = false, IsRich = node.IsRich, ResourceType = node.Type,
                        Race = GetPlayerRace(u.OwnerId), SpawnTick = tick,
                    });
                }

                if (u.GatherWorkTicks >= gatherTotal)
                {
                    // 스타크래프트 정통 채집량: 일반 미네랄/가스 1회 8, 중앙 리치 12
                    int yield = node.IsRich ? 12 : 8;
                    int taken = Math.Min(yield, node.Remaining);
                    node.Remaining -= taken;
                    node.OccupiedByUnitId = -1;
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
            else ChaseWithPathfinding(u, node.Xmm, node.Ymm, tick);
        }

        private void UpdateWorkerReturn(UnitState u, int tick)
        {
            u.IsWaitingForResource = false;
            var myBase = FindNearestBase(u.OwnerId, u.Xmm, u.Ymm, completedOnly: true) ?? FindBase(u.OwnerId);
            if (myBase == null || myBase.Hp <= 0) { u.Order = UnitOrder.Idle; return; }

            long dx = myBase.Xmm - u.Xmm, dy = myBase.Ymm - u.Ymm;
            long dropReach = u.RadiusMm + myBase.RadiusMm + 2_100;
            if (dx * dx + dy * dy <= dropReach * dropReach)
            {
                u.StuckTicks = 0; u.ProgressTicks = 0;
                u.ProgressAnchorXmm = u.Xmm; u.ProgressAnchorYmm = u.Ymm;
                if (u.CarryAmount > 0)
                {
                    if (u.CarryType == ResourceType.TypeB) _resourceB[u.OwnerId] = GetResourceB(u.OwnerId) + u.CarryAmount;
                    else _resourceA[u.OwnerId] = GetResourceA(u.OwnerId) + u.CarryAmount;
                    u.CarryAmount = 0;
                }

                u.Order = UnitOrder.Gather;
                var prevNode = FindResourceNode(u.TargetResourceId);
                ResourceNode nextNode = (prevNode != null && prevNode.Remaining > 0 && (prevNode.OccupiedByUnitId < 0 || prevNode.OccupiedByUnitId == u.Id))
                    ? prevNode
                    : (FindBestResourceNode(myBase.Xmm, myBase.Ymm, u.DesiredResourceType, 400_000, u.OwnerId, u.Id)
                       ?? FindBestResourceNode(myBase.Xmm, myBase.Ymm, null, 400_000, u.OwnerId, u.Id));

                if (nextNode != null)
                {
                    u.TargetResourceId = nextNode.Id;
                    u.DesiredResourceType = nextNode.Type;
                    Terrain.FindPath(u.Xmm, u.Ymm, nextNode.Xmm, nextNode.Ymm, u.Path);
                    u.PathIndex = 0;
                    u.NextRepathTick = tick + 20;
                }
                else u.Order = UnitOrder.Idle;
            }
            else ChaseWithPathfinding(u, myBase.Xmm, myBase.Ymm, tick);
        }

        private void UpdateWorkerConstruct(UnitState u, int tick)
        {
            u.IsWaitingForResource = false;
            var bldg = FindUnit(u.TargetUnitId);
            if (bldg == null || bldg.Hp <= 0 || !bldg.IsUnderConstruction)
            { AssignWorkerToNearestResource(u); return; }

            long dx = bldg.Xmm - u.Xmm, dy = bldg.Ymm - u.Ymm;
            long buildReach = u.RadiusMm + bldg.RadiusMm + 2_100;
            if (dx * dx + dy * dy <= buildReach * buildReach)
            {
                TurnTowards(u, dx, dy);
                u.StuckTicks = 0; u.ProgressTicks = 0;
                u.ProgressAnchorXmm = u.Xmm; u.ProgressAnchorYmm = u.Ymm;
                bldg.BuildProgress++;
                int hpGain = Math.Max(1, (bldg.MaxHp * 9 / 10) / Math.Max(1, bldg.BuildTotalTicks));
                bldg.Hp = Math.Min(bldg.MaxHp, bldg.Hp + hpGain);
                if (bldg.MaxShield > 0)
                {
                    int shGain = Math.Max(1, (bldg.MaxShield * 9 / 10) / Math.Max(1, bldg.BuildTotalTicks));
                    bldg.Shield = Math.Min(bldg.MaxShield, bldg.Shield + shGain);
                }

                if (tick % 2 == 0)
                {
                    _recentWorkEffects.Add(new WorkEffect
                    {
                        FromXmm = u.Xmm, FromYmm = u.Ymm, ToXmm = bldg.Xmm, ToYmm = bldg.Ymm,
                        IsBuild = true, IsRich = false, ResourceType = ResourceType.TypeA,
                        Race = GetPlayerRace(u.OwnerId), SpawnTick = tick,
                    });
                }

                if (bldg.BuildProgress >= bldg.BuildTotalTicks)
                {
                    bldg.IsUnderConstruction = false;
                    bldg.BuildProgress = bldg.BuildTotalTicks;
                    bldg.Hp = Math.Min(bldg.MaxHp, bldg.Hp + bldg.MaxHp / 5);
                    if (bldg.MaxShield > 0) bldg.Shield = bldg.MaxShield;
                    AssignWorkerToBestResource(u, u.DesiredResourceType, bldg.Xmm, bldg.Ymm);
                }
            }
            else ChaseWithPathfinding(u, bldg.Xmm, bldg.Ymm, tick);
        }

        private bool FollowFlowFieldOrDirect(UnitState u, int tick)
        {
            long fdx = u.TargetXmm - u.Xmm, fdy = u.TargetYmm - u.Ymm;
            long fd2 = fdx * fdx + fdy * fdy;

            var ff = FlowFields.GetOrBuild(u.FlowGoalX, u.FlowGoalY, tick);
            long gdx = (ff.GoalX * TerrainMap.TileSizeMm + 500) - u.Xmm;
            long gdy = (ff.GoalY * TerrainMap.TileSizeMm + 500) - u.Ymm;
            long gd2 = gdx * gdx + gdy * gdy;

            if (fd2 <= 5_500L * 5_500L && u.StuckTicks < 4 && HasClearLine(u.Xmm, u.Ymm, u.TargetXmm, u.TargetYmm, u.RadiusMm))
            {
                if (MoveStepWithTerrain(u, u.TargetXmm, u.TargetYmm, tick)) return true;
                if ((u.StuckTicks >= 12 || u.ProgressTicks >= 20) && (fd2 <= 4_500L * 4_500L || gd2 <= 7_500L * 7_500L)) return true;
                return false;
            }

            int curTx = Clamp(u.Xmm / TerrainMap.TileSizeMm, 0, TerrainMap.Width - 1);
            int curTy = Clamp(u.Ymm / TerrainMap.TileSizeMm, 0, TerrainMap.Height - 1);
            byte dir = ff.GetDirection(curTx, curTy);

            if (dir == FlowFieldSlot.DirGoal)
            {
                if (MoveStepWithTerrain(u, u.TargetXmm, u.TargetYmm, tick)) return true;
                if (u.StuckTicks >= 8 || u.ProgressTicks >= 16) return true;
                return false;
            }

            if (dir < 8)
            {
                int steerX, steerY;
                if (u.StuckTicks < 2 && ff.SampleBlendedVector(Terrain, u.Xmm, u.Ymm, out int fvx, out int fvy))
                {
                    ApplyLocalAvoidanceToFlow(u, fvx, fvy, out int finalVx, out int finalVy);
                    steerX = Clamp(u.Xmm + finalVx * 2, 2_000, MapWidthMm - 2_000);
                    steerY = Clamp(u.Ymm + finalVy * 2, 2_000, MapHeightMm - 2_000);
                }
                else
                {
                    steerX = (curTx + TerrainMap.DirX[dir]) * TerrainMap.TileSizeMm + 500;
                    steerY = (curTy + TerrainMap.DirY[dir]) * TerrainMap.TileSizeMm + 500;
                }
                MoveStepWithTerrain(u, steerX, steerY, tick);
                if ((u.StuckTicks >= 16 || u.ProgressTicks >= 28) && (fd2 <= 6_500L * 6_500L || gd2 <= 8_500L * 8_500L)) return true;
                return false;
            }

            ChaseWithPathfinding(u, u.TargetXmm, u.TargetYmm, tick);
            if ((u.StuckTicks >= 16 || u.ProgressTicks >= 28) && (fd2 <= 6_500L * 6_500L || gd2 <= 8_500L * 8_500L)) return true;
            return false;
        }

        private void ApplyLocalAvoidanceToFlow(UnitState u, int flowVx, int flowVy, out int outVx, out int outVy)
        {
            long sepX = 0, sepY = 0, overtakeX = 0, overtakeY = 0;
            int myR = u.RadiusMm;
            int perpX = -flowVy, perpY = flowVx;

            for (int i = 0; i < _units.Count; i++)
            {
                var other = _units[i];
                if (other.Id == u.Id || other.Hp <= 0 || IsBuilding(other.Kind) || other.IsFlying || other.Kind == UnitKind.SpiderMine) continue;
                if (IsWorkerIgnoringUnitCollision(other)) continue;

                long dx = u.Xmm - other.Xmm, dy = u.Ymm - other.Ymm;
                int lookAhead = myR + other.RadiusMm + 2_200;
                if (Math.Abs(dx) > lookAhead || Math.Abs(dy) > lookAhead) continue;

                long d2 = dx * dx + dy * dy;
                if (d2 >= (long)lookAhead * lookAhead) continue;

                int d = d2 == 0 ? 1 : IntSqrt(d2);
                int minSpace = myR + other.RadiusMm + 800;

                if (d < minSpace)
                {
                    int strength = (minSpace - d) * 900 / minSpace;
                    if (d2 == 0)
                    {
                        int side = u.FormationLane != 0 ? (u.FormationLane > 0 ? 1 : -1) : (((u.Id & 1) == 0) ? 1 : -1);
                        sepX += (long)perpX * side * strength / 1000;
                        sepY += (long)perpY * side * strength / 1000;
                    }
                    else { sepX += dx * strength / d; sepY += dy * strength / d; }
                }

                long toOtherX = -dx, toOtherY = -dy;
                if (toOtherX * flowVx + toOtherY * flowVy > 0)
                {
                    bool otherSlowerOrIdle = other.SpeedPerTickMm < u.SpeedPerTickMm || other.Order == UnitOrder.Idle || other.RadiusMm > myR;
                    int overtakeDist = otherSlowerOrIdle ? lookAhead : (minSpace + 650);
                    if (d < overtakeDist)
                    {
                        long cross = toOtherX * flowVy - toOtherY * flowVx;
                        int side = cross > 180_000 ? -1 : (cross < -180_000 ? 1 : (u.FormationLane != 0 ? (u.FormationLane > 0 ? 1 : -1) : (((u.Id & 1) == 0) ? 1 : -1)));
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
                        if (HasClearLine(u.Xmm, u.Ymm, nxtWp.X * TerrainMap.TileSizeMm + 500, nxtWp.Y * TerrainMap.TileSizeMm + 500, u.RadiusMm))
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

            if (MoveStepWithTerrain(u, finalXmm, finalYmm, tick)) return true;
            if (u.StuckTicks >= 20 && (u.Order == UnitOrder.Move || u.Order == UnitOrder.AttackMove))
            {
                long fdx = finalXmm - u.Xmm, fdy = finalYmm - u.Ymm;
                if (fdx * fdx + fdy * fdy <= 4_200L * 4_200L) return true;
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
                if (nextD2 < cdx * cdx + cdy * cdy) return true;
            }
            return false;
        }

        private bool TryCommitStep(UnitState u, int nx, int ny)
        {
            nx = Clamp(nx, 2_000, MapWidthMm - 2_000);
            ny = Clamp(ny, 2_000, MapHeightMm - 2_000);
            if (!Terrain.CanStepBetweenMm(u.Xmm, u.Ymm, nx, ny)) return false;
            if (IsBlockedByBuilding(u, nx, ny)) return false;
            u.Xmm = nx;
            u.Ymm = ny;
            u.HeightLevel = Terrain.GetHeightAtMm(u.Xmm, u.Ymm);
            return true;
        }

        private bool MoveStepWithTerrain(UnitState u, int tx, int ty, int tick)
        {
            int effSpd = GetEffectiveSpeedPerTick(u);
            if (effSpd <= 0) return true;

            int startX = u.Xmm, startY = u.Ymm;
            long dx = tx - u.Xmm, dy = ty - u.Ymm;
            TurnTowards(u, dx, dy);

            int speedPct = Terrain.GetDirectionalSpeedPercent(u.Xmm, u.Ymm, dx, dy);
            u.InShallowWater = Terrain.GetTerrainAtMm(u.Xmm, u.Ymm) == TileTerrain.ShallowWater;
            int step = Math.Max(40, effSpd * speedPct / 100);

            long distSq = dx * dx + dy * dy;
            if (distSq <= (long)step * step)
            {
                if (TryCommitStep(u, tx, ty)) { u.StuckTicks = 0; return true; }
                u.StuckTicks++;
                u.Path.Clear(); u.PathIndex = 0; u.NextRepathTick = 0;
                return false;
            }

            int dist = IntSqrt(distSq);
            if (dist <= 0) return true;

            int vx = (int)(dx * step / dist);
            int vy = (int)(dy * step / dist);

            // 지상 고속 호버 기계(벌처) 가감속·관성 드리프트 적용 (충돌 시 즉시 감쇠해 벽 끼임 방지)
            bool hasGroundInertia = GetInertiaProfile(u.Kind, false, out int gAccelPct, out _, out int gTurnPct);
            if (hasGroundInertia)
            {
                u.ThrustedThisTick = true;
                long gDot = (long)u.VelXmm * vx + (long)u.VelYmm * vy;
                int gBlend = gDot < (long)step * step / 2 ? gTurnPct : gAccelPct;
                int nvx = u.VelXmm + (vx - u.VelXmm) * gBlend / 100;
                int nvy = u.VelYmm + (vy - u.VelYmm) * gBlend / 100;
                long nv2 = (long)nvx * nvx + (long)nvy * nvy;
                if (nv2 > (long)step * step)
                {
                    int nvLen = IntSqrt(nv2);
                    nvx = (int)((long)nvx * step / nvLen);
                    nvy = (int)((long)nvy * step / nvLen);
                }
                vx = nvx;
                vy = nvy;
                if (nv2 > 400) TurnTowards(u, vx, vy);
            }

            bool moved = TryCommitStep(u, u.Xmm + vx, u.Ymm + vy);
            if (hasGroundInertia)
            {
                if (moved) { u.VelXmm = vx; u.VelYmm = vy; }
                else { u.VelXmm /= 2; u.VelYmm /= 2; }
            }
            if (!moved)
            {
                bool cw = ((u.Id + (tick / 50)) & 1) == 0;
                int sx1 = cw ? -vy : vy, sy1 = cw ? vx : -vx;
                int sx2 = -sx1, sy2 = -sy1;

                moved = TryCommitStep(u, u.Xmm + (vx + sx1) * 7 / 10, u.Ymm + (vy + sy1) * 7 / 10)
                     || TryCommitStep(u, u.Xmm + (vx + sx2) * 7 / 10, u.Ymm + (vy + sy2) * 7 / 10)
                     || TryCommitStep(u, u.Xmm + sx1, u.Ymm + sy1)
                     || TryCommitStep(u, u.Xmm + sx2, u.Ymm + sy2)
                     || TryCommitStep(u, u.Xmm + vx, u.Ymm)
                     || TryCommitStep(u, u.Xmm, u.Ymm + vy);
            }

            if (moved && Math.Abs(u.Xmm - startX) + Math.Abs(u.Ymm - startY) >= 40)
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
                    u.Path.Clear(); u.PathIndex = 0; u.NextRepathTick = 0;
                }
            }

            if (Math.Abs(u.Xmm - u.ProgressAnchorXmm) + Math.Abs(u.Ymm - u.ProgressAnchorYmm) >= 1_400)
            {
                u.ProgressAnchorXmm = u.Xmm; u.ProgressAnchorYmm = u.Ymm; u.ProgressTicks = 0;
            }
            else
            {
                u.ProgressTicks++;
                if (u.ProgressTicks == 24) { u.Path.Clear(); u.PathIndex = 0; u.NextRepathTick = 0; }
                else if (u.ProgressTicks >= 48)
                {
                    int curTx = Clamp(u.Xmm / TerrainMap.TileSizeMm, 0, TerrainMap.Width - 1);
                    int curTy = Clamp(u.Ymm / TerrainMap.TileSizeMm, 0, TerrainMap.Height - 1);
                    var escapeTile = Terrain.FindNearestPassableTile(curTx, curTy, u.HeightLevel, Clamp(tx / TerrainMap.TileSizeMm, 0, TerrainMap.Width - 1), Clamp(ty / TerrainMap.TileSizeMm, 0, TerrainMap.Height - 1));
                    int edx = Clamp((escapeTile.X * TerrainMap.TileSizeMm + 500) - u.Xmm, -step, step);
                    int edy = Clamp((escapeTile.Y * TerrainMap.TileSizeMm + 500) - u.Ymm, -step, step);
                    if (edx != 0 || edy != 0) TryCommitStep(u, u.Xmm + edx, u.Ymm + edy);
                    u.Path.Clear(); u.PathIndex = 0; u.NextRepathTick = 0;
                    u.ProgressAnchorXmm = u.Xmm; u.ProgressAnchorYmm = u.Ymm; u.ProgressTicks = 16;
                }
            }
            return false;
        }

        private bool HasClearLine(int x0, int y0, int x1, int y1, int moverRadiusMm = 0)
        {
            int dx = x1 - x0, dy = y1 - y0;
            int steps = Math.Max(Math.Abs(dx), Math.Abs(dy)) / 600;
            if (steps <= 1) return Terrain.CanStepBetweenMm(x0, y0, x1, y1);
            if (steps > 24) return false;

            int prevTx = Clamp(x0 / TerrainMap.TileSizeMm, 0, TerrainMap.Width - 1);
            int prevTy = Clamp(y0 / TerrainMap.TileSizeMm, 0, TerrainMap.Height - 1);

            for (int i = 1; i <= steps; i++)
            {
                int px = x0 + dx * i / steps, py = y0 + dy * i / steps;
                if (!Terrain.IsPassableAtMm(px, py)) return false;
                if (moverRadiusMm > 0 && i < steps)
                {
                    for (int bIdx = 0; bIdx < _units.Count; bIdx++)
                    {
                        var b = _units[bIdx];
                        if (b.Hp <= 0 || !IsBuilding(b.Kind)) continue;
                        int blockR = b.RadiusMm + Math.Min(moverRadiusMm, 700) - 150;
                        long bdx = px - b.Xmm, bdy = py - b.Ymm;
                        if (bdx * bdx + bdy * bdy < (long)blockR * blockR) return false;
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
                    prevTx = tx; prevTy = ty;
                }
            }
            return true;
        }

        private static bool IsWorkerIgnoringUnitCollision(UnitState u)
            => u.Kind == UnitKind.Worker && (u.Order == UnitOrder.Gather || u.Order == UnitOrder.ReturnResource);

        /// <summary>32x32 공간 그리드 기반 고속 결정론적 분리 (지상·공중 레이어 분리, 8인 FFA 400+유닛 대응).</summary>
        private void ApplySeparation()
        {
            int n = Math.Min(_units.Count, _sepNext.Length);
            Array.Fill(_sepCellHead, -1);

            for (int i = 0; i < n; i++)
            {
                var u = _units[i];
                if (u.Hp <= 0 || u.Kind == UnitKind.SpiderMine || u.Kind == UnitKind.Interceptor)
                { _sepNext[i] = -1; continue; }
                int cx = Clamp(u.Xmm / SepCellShiftMm, 0, SepGridDim - 1);
                int cy = Clamp(u.Ymm / SepCellShiftMm, 0, SepGridDim - 1);
                int cell = cy * SepGridDim + cx;
                _sepNext[i] = _sepCellHead[cell];
                _sepCellHead[cell] = i;
            }

            for (int i = 0; i < n; i++)
            {
                var a = _units[i];
                if (a.Hp <= 0 || a.Kind == UnitKind.SpiderMine || a.Kind == UnitKind.Interceptor) continue;
                bool aBldg = IsBuilding(a.Kind);
                bool aNoCol = !aBldg && IsWorkerIgnoringUnitCollision(a);
                int cx = Clamp(a.Xmm / SepCellShiftMm, 0, SepGridDim - 1);
                int cy = Clamp(a.Ymm / SepCellShiftMm, 0, SepGridDim - 1);

                for (int dyC = -1; dyC <= 1; dyC++)
                {
                    int ny = cy + dyC;
                    if ((uint)ny >= SepGridDim) continue;
                    for (int dxC = -1; dxC <= 1; dxC++)
                    {
                        int nx = cx + dxC;
                        if ((uint)nx >= SepGridDim) continue;
                        int j = _sepCellHead[ny * SepGridDim + nx];
                        while (j >= 0)
                        {
                            if (j > i)
                            {
                                var b = _units[j];
                                if (b.Hp > 0 && a.IsFlying == b.IsFlying)
                                {
                                    bool bBldg = IsBuilding(b.Kind);
                                    if (!(aBldg && bBldg) &&
                                        !(!aBldg && !bBldg && (aNoCol || IsWorkerIgnoringUnitCollision(b))) &&
                                        !(!aBldg && !bBldg && !IsEnemy(a.OwnerId, b.OwnerId) && (a.ProgressTicks >= 22 || b.ProgressTicks >= 22)))
                                    {
                                        int minDist = a.RadiusMm + b.RadiusMm;
                                        int maxPush = 190;
                                        if (!aBldg && !bBldg && !IsEnemy(a.OwnerId, b.OwnerId) && a.Order != UnitOrder.Idle && b.Order != UnitOrder.Idle)
                                        { minDist = minDist * 95 / 100; maxPush = 150; }

                                        long dx = a.Xmm - b.Xmm, dy = a.Ymm - b.Ymm;
                                        long d2 = dx * dx + dy * dy;
                                        if (d2 < (long)minDist * minDist)
                                        {
                                            int d = d2 == 0 ? 1 : IntSqrt(d2);
                                            int push = Math.Min(maxPush, (minDist - d) / 2 + 1);
                                            int px = d2 == 0 ? push : (int)(dx * push / d);
                                            int py = d2 == 0 ? 0 : (int)(dy * push / d);

                                            bool aFixed = aBldg || a.IsSieged || a.IsBurrowed;
                                            bool bFixed = bBldg || b.IsSieged || b.IsBurrowed;

                                            if (!aFixed)
                                            {
                                                int anx = Clamp(a.Xmm + px, 2_000, MapWidthMm - 2_000);
                                                int any = Clamp(a.Ymm + py, 2_000, MapHeightMm - 2_000);
                                                if (a.IsFlying || (Terrain.CanStepBetweenMm(a.Xmm, a.Ymm, anx, any) && !IsBlockedByBuilding(a, anx, any)))
                                                {
                                                    a.Xmm = anx; a.Ymm = any;
                                                    if (!a.IsFlying) a.HeightLevel = Terrain.GetHeightAtMm(a.Xmm, a.Ymm);
                                                }
                                            }
                                            if (!bFixed)
                                            {
                                                int bnx = Clamp(b.Xmm - px, 2_000, MapWidthMm - 2_000);
                                                int bny = Clamp(b.Ymm - py, 2_000, MapHeightMm - 2_000);
                                                if (b.IsFlying || (Terrain.CanStepBetweenMm(b.Xmm, b.Ymm, bnx, bny) && !IsBlockedByBuilding(b, bnx, bny)))
                                                {
                                                    b.Xmm = bnx; b.Ymm = bny;
                                                    if (!b.IsFlying) b.HeightLevel = Terrain.GetHeightAtMm(b.Xmm, b.Ymm);
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                            j = _sepNext[j];
                        }
                    }
                }
            }
        }

        #endregion

        #region 상태 해시 & 스냅샷 (8인 FFA + 스타크래프트 풀기믹 100% 커버)

        public uint ComputeStateHash()
        {
            uint hash = unchecked((uint)_nextUnitId * SimulationConst.HashPrime1);
            hash ^= unchecked((uint)_winnerPlayerId * SimulationConst.HashPrime2);
            hash ^= unchecked((uint)(_nextProjectileId * 13 + _nextSpellZoneId * 29 + SimAiPlayerMask * 7) * SimulationConst.HashPrime3);
            hash ^= unchecked((uint)(GatherSpeedPercent * 31 + ProductionSpeedPercent * 17 + ActivePlayerCount * 43) * SimulationConst.HashPrime1);

            for (int p = 1; p <= MaxPlayers; p++)
            {
                hash ^= unchecked((uint)GetResourceA(p) * (p % 2 == 0 ? SimulationConst.HashPrime1 : SimulationConst.HashPrime3));
                hash ^= unchecked((uint)GetResourceB(p) * (p % 2 == 0 ? SimulationConst.HashPrime2 : SimulationConst.HashPrime1));
                var a = _playerAuto[p];
                uint mixSum = 0;
                for (int m = 0; m < StarCraftSpecs.MaxMixSlots; m++)
                    mixSum = unchecked(mixSum * 37u + (uint)(a.TargetMixPct[m] + 1));

                uint aMix = unchecked((uint)(
                    (a.AutoOpsEnabled ? 1 : 0) + ((int)a.Race << 1) + ((int)a.GatherPolicy << 3) +
                    (a.SaveMode ? 32 : 0) + (a.AutoWorker ? 64 : 0) + (a.AutoJoin ? 128 : 0) +
                    (a.FreeWorkerSpawnTimer * 29) + (a.WeaponLv << 13) + (a.ArmorLv << 15) +
                    (a.GatherLv << 17) + (a.ProdLv << 19) + ((a.ActiveResearchKind + 2) << 21) +
                    (a.ResearchProgress * 7) + (a.ResearchQueue.Count * 31) + (a.PlannedBuilds.Count * 53) +
                    (_simAiTrainIndex[p] * 11) + (_simAiWaveCounter[p] * 19) +
                    (a.HasRally ? (a.RallyXmm * 3 + a.RallyYmm * 5) : 0))) ^ mixSum;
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
                hash ^= unchecked((uint)(u.OwnerId * 17 + (int)u.Kind * 31) * SimulationConst.HashPrime2);
                hash ^= unchecked((uint)u.Xmm * SimulationConst.HashPrime3);
                hash ^= unchecked((uint)u.Ymm * SimulationConst.HashPrime1);
                hash ^= unchecked((uint)(u.VelXmm * 13 + u.VelYmm * 29) * SimulationConst.HashPrime2);
                hash ^= unchecked((uint)(u.Hp * 7 + u.Shield * 13 + u.Energy * 3 + u.PlagueTicksLeft * 11 + u.MatrixHp * 17 + u.IrradiateTicksLeft * 19 + u.LockdownTicksLeft * 23 + u.StasisTicksLeft * 29 + u.EnsnareTicksLeft * 31 + u.AcidSpores * 37 + u.LifeTicksLeft * 41 + u.RevealTicksLeft * 43 + u.DetectedByMask * 47) * SimulationConst.HashPrime2);
                hash ^= unchecked((uint)(u.CooldownLeft * 5 + u.FacingDeg * 19 + (u.IsSieged ? 1 : 0) + (u.IsBurrowed ? 2 : 0) + (u.IsCloaked ? 4 : 0) + (u.IsArbiterCloaked ? 8 : 0) + u.MorphTicksLeft * 23 + u.StimTicksLeft * 29 + u.MinesLeft * 37 + u.ParentUnitId * 41) * SimulationConst.HashPrime3);
                hash ^= unchecked((uint)(u.CarryAmount * 53 + (int)u.CarryType * 7 + (int)u.DesiredResourceType * 11 + (u.IsWaitingForResource ? 29 : 0) + u.GatherWorkTicks * 17 + u.BuildProgress * 19 + (u.IsUnderConstruction ? 1 : 0)) * SimulationConst.HashPrime3);
                hash ^= unchecked((uint)(u.TrainProgress * 23 + u.TrainTotalTicks * 13 + u.TrainQueue.Count * 41) * SimulationConst.HashPrime2);
                for (int q = 0; q < u.TrainQueue.Count; q++)
                    hash ^= unchecked((uint)((int)u.TrainQueue[q] + 1) * (uint)(q + 3) * SimulationConst.HashPrime3);
                hash ^= unchecked((uint)((int)u.Order * 31 + (u.InShallowWater ? 1 : 0) + u.HeightLevel * 7 + (u.UseFlowField ? 127 : 0) + u.FlowGoalX * 13 + u.FlowGoalY * 29 + (u.FormationLane + 4) * 5 + ((int)u.Stance * 43) + (u.AutoProductionDisabled ? 89 : 0)) * SimulationConst.HashPrime1);
                hash = (hash << 5) | (hash >> 27);
            }

            for (int i = 0; i < _projectiles.Count; i++)
            {
                var pr = _projectiles[i];
                hash ^= unchecked((uint)(pr.Id * 17 + pr.Xmm * 3 + pr.Ymm * 5 + pr.TargetUnitId * 11 + pr.BouncesLeft * 29 + (int)pr.Kind * 37) * SimulationConst.HashPrime2);
            }

            for (int i = 0; i < _spellZones.Count; i++)
            {
                var sz = _spellZones[i];
                hash ^= unchecked((uint)(sz.Id * 23 + sz.Xmm * 7 + sz.Ymm * 13 + sz.TicksLeft * 19 + sz.PulseCooldown * 31) * SimulationConst.HashPrime3);
            }
            return hash;
        }

        public string DescribeState()
            => $"winner={_winnerPlayerId} players={ActivePlayerCount} units={_units.Count} proj={_projectiles.Count} spells={_spellZones.Count}";

        public void WriteSnapshot(SnapshotWriter w)
        {
            w.Int(nameof(ActivePlayerCount), ActivePlayerCount);
            w.Int(nameof(SelectedMap), (int)SelectedMap);
            for (int tp = 1; tp <= MaxPlayers; tp++) w.Int("Team", ConfiguredTeams[tp]);
            w.Int(nameof(SimAiPlayerMask), SimAiPlayerMask);
            w.Int(nameof(GatherSpeedPercent), GatherSpeedPercent);
            w.Int(nameof(ProductionSpeedPercent), ProductionSpeedPercent);
            w.Int(nameof(_nextUnitId), _nextUnitId);
            w.Int(nameof(_nextResourceId), _nextResourceId);
            w.Int(nameof(_nextProjectileId), _nextProjectileId);
            w.Int(nameof(_nextSpellZoneId), _nextSpellZoneId);
            w.Int(nameof(_trainSpawnCursor), _trainSpawnCursor);
            w.Int(nameof(_winnerPlayerId), _winnerPlayerId);
            w.DictIntInt(nameof(_resourceA), _resourceA);
            w.DictIntInt(nameof(_resourceB), _resourceB);

            for (int p = 1; p <= MaxPlayers; p++)
            {
                var a = _playerAuto[p];
                w.Int("ARace", (int)a.Race);
                w.Bool("AEn", a.AutoOpsEnabled);
                w.Int("AGp", (int)a.GatherPolicy);
                w.Bool("ASv", a.SaveMode);
                w.Bool("AWk", a.AutoWorker);
                w.Bool("AJn", a.AutoJoin);
                for (int m = 0; m < StarCraftSpecs.MaxMixSlots; m++) w.Int("AMix", a.TargetMixPct[m]);
                w.Int("AFwt", a.FreeWorkerSpawnTimer);
                w.Int("APbC", a.PlannedBuilds.Count);
                for (int pb = 0; pb < a.PlannedBuilds.Count; pb++)
                {
                    w.Int("APbK", (int)a.PlannedBuilds[pb].Kind);
                    w.Int("APbX", a.PlannedBuilds[pb].Xmm);
                    w.Int("APbY", a.PlannedBuilds[pb].Ymm);
                }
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
                w.Int("AiTr", _simAiTrainIndex[p]);
                w.Int("AiWv", _simAiWaveCounter[p]);
            }

            w.Int("NodeCount", _resourceNodes.Count);
            for (int i = 0; i < _resourceNodes.Count; i++)
            {
                var rn = _resourceNodes[i];
                w.Int("NId", rn.Id); w.Int("NX", rn.Xmm); w.Int("NY", rn.Ymm);
                w.Int("NRem", rn.Remaining); w.Int("NMax", rn.MaxAmount);
                w.Bool("NRich", rn.IsRich); w.Int("NType", (int)rn.Type); w.Int("NOcc", rn.OccupiedByUnitId);
            }

            w.Int("UnitCount", _units.Count);
            for (int i = 0; i < _units.Count; i++)
            {
                var u = _units[i];
                w.Int("Id", u.Id); w.Int("Owner", u.OwnerId); w.Int("Kind", (int)u.Kind);
                w.Int("X", u.Xmm); w.Int("Y", u.Ymm); w.Int("VX", u.VelXmm); w.Int("VY", u.VelYmm);
                w.Int("Hp", u.Hp); w.Int("Sh", u.Shield); w.Int("ShD", u.ShieldRegenDelayTicks);
                w.Int("En", u.Energy); w.Int("Cd", u.CooldownLeft); w.Int("Facing", u.FacingDeg);
                w.Bool("Siege", u.IsSieged); w.Bool("Burr", u.IsBurrowed); w.Int("Mrph", u.MorphTicksLeft);
                w.Int("Stim", u.StimTicksLeft); w.Int("Mine", u.MinesLeft); w.Int("MineCd", u.MinePlaceCooldown);
                w.Int("Par", u.ParentUnitId); w.Int("CSpn", u.CarrierSpawnTimer);
                w.Int("Plg", u.PlagueTicksLeft); w.Int("Rgn", u.RegenAccum);
                w.Int("MtxH", u.MatrixHp); w.Int("MtxT", u.MatrixTicksLeft);
                w.Int("IrrT", u.IrradiateTicksLeft); w.Int("LckT", u.LockdownTicksLeft);
                w.Int("StsT", u.StasisTicksLeft); w.Int("EnsT", u.EnsnareTicksLeft);
                w.Int("ASp", u.AcidSpores); w.Int("ASpT", u.AcidSporeTicksLeft);
                w.Int("LifT", u.LifeTicksLeft);
                w.Bool("Clk", u.IsCloaked); w.Bool("AClk", u.IsArbiterCloaked);
                w.Int("RevT", u.RevealTicksLeft); w.Int("DetM", u.DetectedByMask);
                w.Int("Order", (int)u.Order); w.Int("TX", u.TargetXmm); w.Int("TY", u.TargetYmm);
                w.Int("PX", u.PatrolAnchorXmm); w.Int("PY", u.PatrolAnchorYmm);
                w.Int("Tgt", u.TargetUnitId); w.Int("Stance", (int)u.Stance); w.Bool("AutoDis", u.AutoProductionDisabled);
                w.Int("Carry", u.CarryAmount); w.Int("CarryType", (int)u.CarryType);
                w.Int("DesiredType", (int)u.DesiredResourceType); w.Int("TgtRes", u.TargetResourceId);
                w.Int("GatherT", u.GatherWorkTicks); w.Int("GatherTot", u.GatherTotalTicks); w.Bool("WaitRes", u.IsWaitingForResource);
                w.Bool("UnderBuild", u.IsUnderConstruction); w.Int("BuildProg", u.BuildProgress); w.Int("BuildTot", u.BuildTotalTicks);
                w.Int("TrainProg", u.TrainProgress); w.Int("TrainTot", u.TrainTotalTicks);
                w.Int("TrainQCount", u.TrainQueue.Count);
                for (int q = 0; q < u.TrainQueue.Count; q++) w.Int("TrainQItem", (int)u.TrainQueue[q]);
                w.Bool("Shallow", u.InShallowWater); w.Int("Height", u.HeightLevel);
                w.Bool("UseFF", u.UseFlowField); w.Int("FFX", u.FlowGoalX); w.Int("FFY", u.FlowGoalY);
                w.Int("Lane", u.FormationLane); w.ListVec2I("Path", u.Path);
                w.Int("PathIdx", u.PathIndex); w.Int("Repath", u.NextRepathTick);
                w.Int("Stuck", u.StuckTicks); w.Int("ProgX", u.ProgressAnchorXmm);
                w.Int("ProgY", u.ProgressAnchorYmm); w.Int("ProgT", u.ProgressTicks);
            }

            w.Int("ProjCount", _projectiles.Count);
            for (int i = 0; i < _projectiles.Count; i++)
            {
                var pr = _projectiles[i];
                w.Int("PId", pr.Id); w.Int("POw", pr.OwnerId); w.Int("PSrc", pr.SourceUnitId); w.Int("PTgt", pr.TargetUnitId);
                w.Int("PX", pr.Xmm); w.Int("PY", pr.Ymm); w.Int("PTX", pr.TargetXmm); w.Int("PTY", pr.TargetYmm);
                w.Int("PSpd", pr.SpeedPerTickMm); w.Int("PDmg", pr.Damage); w.Int("PDt", (int)pr.DmgType);
                w.Int("PSpl", pr.SplashRadiusMm); w.Bool("PAir", pr.AirOnly); w.Bool("PGnd", pr.GroundOnly);
                w.Bool("PHom", pr.IsHoming); w.Int("PKnd", (int)pr.Kind); w.Int("PBnc", pr.BouncesLeft);
                w.Int("PH1", pr.HitId1); w.Int("PH2", pr.HitId2); w.Int("PLif", pr.LifeTicks);
            }

            w.Int("SpellCount", _spellZones.Count);
            for (int i = 0; i < _spellZones.Count; i++)
            {
                var sz = _spellZones[i];
                w.Int("SId", sz.Id); w.Int("SOw", sz.OwnerId); w.Int("SKnd", (int)sz.Kind);
                w.Int("SX", sz.Xmm); w.Int("SY", sz.Ymm); w.Int("SRad", sz.RadiusMm);
                w.Int("STk", sz.TicksLeft); w.Int("SCd", sz.PulseCooldown); w.Int("SDmg", sz.DamagePerPulse);
            }
        }

        public void ReadSnapshot(SnapshotReader r)
        {
            ActivePlayerCount = r.Int();
            var savedMap = (MapKind)r.Int();
            if (savedMap != SelectedMap || Terrain.CurrentMap != savedMap)
            {
                SelectedMap = savedMap;
                Terrain.BuildMap(savedMap);
            }
            for (int tp = 1; tp <= MaxPlayers; tp++) ConfiguredTeams[tp] = r.Int();
            SimAiPlayerMask = r.Int();
            GatherSpeedPercent = r.Int();
            ProductionSpeedPercent = r.Int();
            int savedNextUnitId = r.Int();
            _nextUnitId = savedNextUnitId;
            _nextResourceId = r.Int();
            _nextProjectileId = r.Int();
            _nextSpellZoneId = r.Int();
            _trainSpawnCursor = r.Int();
            _winnerPlayerId = r.Int();
            r.DictIntIntInto(_resourceA);
            r.DictIntIntInto(_resourceB);

            for (int p = 1; p <= MaxPlayers; p++)
            {
                var a = _playerAuto[p];
                a.Race = (RaceKind)r.Int();
                ConfiguredRaces[p] = a.Race;
                a.AutoOpsEnabled = r.Bool();
                a.GatherPolicy = (AutoGatherPolicy)r.Int();
                a.SaveMode = r.Bool();
                a.AutoWorker = r.Bool();
                a.AutoJoin = r.Bool();
                for (int m = 0; m < StarCraftSpecs.MaxMixSlots; m++) a.TargetMixPct[m] = r.Int();
                a.FreeWorkerSpawnTimer = r.Int();
                int pbc = r.Int();
                a.PlannedBuilds.Clear();
                for (int pb = 0; pb < pbc; pb++)
                    a.PlannedBuilds.Add(new PlannedBuild { Kind = (UnitKind)r.Int(), Xmm = r.Int(), Ymm = r.Int() });
                a.HasRally = r.Bool(); a.RallyXmm = r.Int(); a.RallyYmm = r.Int();
                a.WeaponLv = r.Int(); a.ArmorLv = r.Int(); a.GatherLv = r.Int(); a.ProdLv = r.Int();
                a.ActiveResearchKind = r.Int(); a.ResearchProgress = r.Int(); a.ResearchTotalTicks = r.Int();
                int rq = r.Int();
                a.ResearchQueue.Clear();
                for (int q = 0; q < rq; q++) a.ResearchQueue.Add(r.Int());
                _simAiTrainIndex[p] = r.Int();
                _simAiWaveCounter[p] = r.Int();
            }

            int nodeCount = r.Int();
            _resourceNodes.Clear();
            for (int i = 0; i < nodeCount; i++)
            {
                _resourceNodes.Add(new ResourceNode
                {
                    Id = r.Int(), Xmm = r.Int(), Ymm = r.Int(), Remaining = r.Int(),
                    MaxAmount = r.Int(), IsRich = r.Bool(), Type = (ResourceType)r.Int(), OccupiedByUnitId = r.Int(),
                });
            }

            int count = r.Int();
            _units.Clear();
            Terrain.ClearBuildingBlocks();
            for (int i = 0; i < count; i++)
            {
                int id = r.Int(), owner = r.Int();
                var kind = (UnitKind)r.Int();
                int x = r.Int(), y = r.Int(), vx = r.Int(), vy = r.Int();
                var u = SpawnUnit(owner, kind, x, y, underConstruction: false, ejectOverlapping: false);
                u.Id = id;
                u.VelXmm = vx; u.VelYmm = vy;
                u.Hp = r.Int();
                if (u.Hp <= 0 && IsBuilding(u.Kind)) Terrain.SetBuildingBlocked(u.Xmm, u.Ymm, u.RadiusMm, false);
                u.Shield = r.Int(); u.ShieldRegenDelayTicks = r.Int();
                u.Energy = r.Int(); u.CooldownLeft = r.Int();
                u.FacingDeg = r.Int(); u.PrevFacingDeg = u.FacingDeg;
                u.IsSieged = r.Bool(); u.IsBurrowed = r.Bool(); u.MorphTicksLeft = r.Int();
                u.StimTicksLeft = r.Int(); u.MinesLeft = r.Int(); u.MinePlaceCooldown = r.Int();
                u.ParentUnitId = r.Int(); u.CarrierSpawnTimer = r.Int();
                u.PlagueTicksLeft = r.Int(); u.RegenAccum = r.Int();
                u.MatrixHp = r.Int(); u.MatrixTicksLeft = r.Int();
                u.IrradiateTicksLeft = r.Int(); u.LockdownTicksLeft = r.Int();
                u.StasisTicksLeft = r.Int(); u.EnsnareTicksLeft = r.Int();
                u.AcidSpores = r.Int(); u.AcidSporeTicksLeft = r.Int();
                u.LifeTicksLeft = r.Int();
                u.IsCloaked = r.Bool(); u.IsArbiterCloaked = r.Bool();
                u.RevealTicksLeft = r.Int(); u.DetectedByMask = (byte)r.Int();
                u.Order = (UnitOrder)r.Int(); u.TargetXmm = r.Int(); u.TargetYmm = r.Int();
                u.PatrolAnchorXmm = r.Int(); u.PatrolAnchorYmm = r.Int();
                u.TargetUnitId = r.Int(); u.Stance = (UnitStance)r.Int(); u.AutoProductionDisabled = r.Bool();
                u.CarryAmount = r.Int(); u.CarryType = (ResourceType)r.Int();
                u.DesiredResourceType = (ResourceType)r.Int(); u.TargetResourceId = r.Int();
                u.GatherWorkTicks = r.Int(); u.GatherTotalTicks = r.Int(); u.IsWaitingForResource = r.Bool();
                u.IsUnderConstruction = r.Bool(); u.BuildProgress = r.Int(); u.BuildTotalTicks = r.Int();
                u.TrainProgress = r.Int(); u.TrainTotalTicks = r.Int();
                int qCount = r.Int();
                u.TrainQueue.Clear();
                for (int q = 0; q < qCount; q++) u.TrainQueue.Add((UnitKind)r.Int());
                u.InShallowWater = r.Bool(); u.HeightLevel = r.Int();
                u.UseFlowField = r.Bool(); u.FlowGoalX = r.Int(); u.FlowGoalY = r.Int();
                u.FormationLane = (sbyte)r.Int(); r.ListVec2IInto(u.Path);
                u.PathIndex = r.Int(); u.NextRepathTick = r.Int();
                u.StuckTicks = r.Int(); u.ProgressAnchorXmm = r.Int();
                u.ProgressAnchorYmm = r.Int(); u.ProgressTicks = r.Int();
            }
            _nextUnitId = savedNextUnitId;

            int pCount = r.Int();
            _projectiles.Clear();
            for (int i = 0; i < pCount; i++)
            {
                int id = r.Int(), ow = r.Int(), src = r.Int(), tgt = r.Int();
                int px = r.Int(), py = r.Int(), ptx = r.Int(), pty = r.Int();
                _projectiles.Add(new ProjectileState
                {
                    Id = id, OwnerId = ow, SourceUnitId = src, TargetUnitId = tgt,
                    Xmm = px, Ymm = py, PrevXmm = px, PrevYmm = py, TargetXmm = ptx, TargetYmm = pty,
                    SpeedPerTickMm = r.Int(), Damage = r.Int(), DmgType = (DamageType)r.Int(),
                    SplashRadiusMm = r.Int(), AirOnly = r.Bool(), GroundOnly = r.Bool(),
                    IsHoming = r.Bool(), Kind = (ProjectileKind)r.Int(), BouncesLeft = r.Int(),
                    HitId1 = r.Int(), HitId2 = r.Int(), LifeTicks = r.Int(),
                });
            }

            int sCount = r.Int();
            _spellZones.Clear();
            for (int i = 0; i < sCount; i++)
            {
                _spellZones.Add(new SpellZoneState
                {
                    Id = r.Int(), OwnerId = r.Int(), Kind = (SpellZoneKind)r.Int(),
                    Xmm = r.Int(), Ymm = r.Int(), RadiusMm = r.Int(),
                    TicksLeft = r.Int(), PulseCooldown = r.Int(), DamagePerPulse = r.Int(),
                });
            }

            FlowFields.Clear(resetStats: false);
            _recentEffects.Clear();
            _recentWorkEffects.Clear();
            FogOfWar.Reset(Terrain);
            FogOfWar.UpdateAll(this);
        }

        #endregion

        #region 결정론 수학 헬퍼

        private static void TurnTowards(UnitState u, long dx, long dy)
        {
            if (u.TurnRateDegPerTick <= 0 || (dx == 0 && dy == 0)) return;
            int desired = IntAtan2Deg(dx, dy);
            int diff = ((desired - u.FacingDeg + 540) % 360) - 180;
            int step = Clamp(diff, -u.TurnRateDegPerTick, u.TurnRateDegPerTick);
            u.FacingDeg = (u.FacingDeg + step + 360) % 360;
        }

        private static readonly int[] AtanLutDeciDeg = { 0, 36, 71, 106, 140, 174, 206, 236, 266, 294, 320, 345, 369, 391, 412, 432, 450 };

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
            int a = AtanLutDeciDeg[idx], b = AtanLutDeciDeg[idx + 1];
            return (a + (int)((b - a) * rem / den) + 5) / 10;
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

        #endregion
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
            if (c.SubType == 1) _sys.IssueSmartSpecialAbility(c.PlayerId, c.UnitIds, tick);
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
            else if (c.SubType == 8 && c.Payload != null && c.Payload.Length >= 2)
                _sys.IssueResearchAction(c.PlayerId, c.Payload);
            else if (c.SubType == 9 && c.Payload != null && c.Payload.Length >= 1)
                _sys.IssueSetStance(c.PlayerId, c.UnitIds, (UnitStance)c.Payload[0]);
            else if (c.SubType == 10 && c.Payload != null && c.Payload.Length >= 4)
                _sys.IssueToggleBuildingAutoProd(c.PlayerId, BitConverter.ToInt32(c.Payload, 0));
            else if (c.SubType == 11 && c.Payload != null && c.Payload.Length >= 4)
                _sys.IssueTrainAtBuilding(c.PlayerId, BitConverter.ToInt32(c.Payload, 0));
            else if (c.SubType == 12 && c.Payload != null && c.Payload.Length >= 4)
                _sys.IssueSetRadialMix(c.PlayerId, c.Payload);
            else if (c.SubType == 13 && c.Payload != null && c.Payload.Length >= 1)
                _sys.IssueCancelPlannedBuild(c.PlayerId, c.Payload[0]);
        }
    }
}
