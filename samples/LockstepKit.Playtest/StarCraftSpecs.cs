using System;

namespace LockstepKit.Playtest
{
    public enum RaceKind : byte
    {
        Terran = 0,
        Protoss = 1,
        Zerg = 2,
    }

    public enum UnitSize : byte
    {
        Small = 0,
        Medium = 1,
        Large = 2,
    }

    public enum DamageType : byte
    {
        Normal = 0,
        Concussive = 1, // 소 100% / 중 50% / 대 25%
        Explosive = 2,  // 소 50% / 중 75% / 대 100%
        Spell = 3,      // 방어력·크기 무시 100%
    }

    public enum WeaponLayer : byte
    {
        None = 0,
        GroundOnly = 1,
        AirOnly = 2,
        Both = 3,
    }

    public enum SplashKind : byte
    {
        None = 0,
        Radial = 1,
        Line = 2,
        Bounce3 = 3,
    }

    public enum RoleBucket : byte
    {
        Frontline = 1,
        Ranged = 2,
        AirSpecial = 3,
    }

    public enum ProjectileKind : byte
    {
        DragoonBolt = 0,
        Missile = 1,
        Scarab = 2,
        Yamato = 3,
        GuardianAcid = 4,
        BounceGlaive = 5,
    }

    public enum SpellZoneKind : byte
    {
        PsionicStorm = 0,
        Plague = 1,
    }

    public enum UnitKind
    {
        // 공통 구조물 슬롯 (종족별 이름·외형·스탯 매핑)
        Base = 0,
        Worker = 4,
        Barracks = 5,   // 테란 배럭 / 프로토스 게이트웨이 / 저그 스포닝풀
        Turret = 6,     // 미사일터렛(대공) / 포톤캐논(지·공) / 방어콜로니(지·공)
        Starport = 7,   // 스타포트 / 스타게이트 / 스파이어 (공중 생산)
        Factory = 8,    // 팩토리 / 로보틱스 / 진화굴 (중기계·고급 지상 생산)

        // 레거시 호환 별칭
        Infantry = 10,
        Ranger = 15,
        Heavy = 14,
        Range = 7,

        // ── 테란 전투 유닛 (10..17) ──
        Marine = 10,
        Firebat = 11,
        Medic = 12,
        Vulture = 13,
        SiegeTank = 14,
        Goliath = 15,
        Wraith = 16,
        Battlecruiser = 17,

        // ── 프로토스 전투 유닛 (20..26) ──
        Zealot = 20,
        Dragoon = 21,
        HighTemplar = 22,
        Archon = 23,
        Reaver = 24,
        Corsair = 25,
        Carrier = 26,

        // ── 저그 전투 유닛 (30..37) ──
        Zergling = 30,
        Hydralisk = 31,
        Lurker = 32,
        Ultralisk = 33,
        Defiler = 34,
        Mutalisk = 35,
        Guardian = 36,
        Scourge = 37,

        // ── 소환/매설 서브 엔티티 (40..41) ──
        SpiderMine = 40,
        Interceptor = 41,
    }

    public readonly struct UnitSpec
    {
        public readonly UnitKind Kind;
        public readonly RaceKind Race;
        public readonly string ShortName;
        public readonly string FullName;
        public readonly UnitKind ProducerBuilding;
        public readonly RoleBucket Role;
        public readonly int CostA; // Minerals
        public readonly int CostB; // Gas
        public readonly int TrainTicks;
        public readonly int SpawnCount; // 저글링·스커지 2기 동시 부화!

        public readonly int MaxHp;
        public readonly int MaxShield;
        public readonly int MaxEnergy; // x10 스케일 (2000 = 200.0)
        public readonly int Armor;
        public readonly int ArmorPerUpgrade;
        public readonly UnitSize Size;
        public readonly int RadiusMm;
        public readonly int SpeedPerTickMm;
        public readonly int TurnRateDeg;
        public readonly bool IsFlying;
        public readonly bool IsBio;

        // 대지 무기
        public readonly int GroundDamage;
        public readonly int GroundDamagePerUpgrade;
        public readonly DamageType GroundDamageType;
        public readonly int GroundRangeMm;
        public readonly int GroundCooldownTicks;

        // 대공 무기
        public readonly int AirDamage;
        public readonly int AirDamagePerUpgrade;
        public readonly DamageType AirDamageType;
        public readonly int AirRangeMm;
        public readonly int AirCooldownTicks;

        public readonly int MinRangeMm;
        public readonly SplashKind Splash;
        public readonly int SplashRadiusMm;
        public readonly bool UsesProjectile;
        public readonly ProjectileKind Projectile;
        public readonly bool IsSuicide;
        public readonly bool CanStim;
        public readonly bool CanSiege;
        public readonly bool CanBurrow;
        public readonly bool IsMedic;
        public readonly bool HasMines;
        public readonly bool HasYamato;
        public readonly bool HasStorm;
        public readonly bool HasPlague;
        public readonly bool IsCarrier;

        // 방사 도형 패드 색상
        public readonly float ColorR, ColorG, ColorB;

        public WeaponLayer Layer
        {
            get
            {
                bool g = GroundDamage > 0;
                bool a = AirDamage > 0;
                if (g && a) return WeaponLayer.Both;
                if (g) return WeaponLayer.GroundOnly;
                if (a) return WeaponLayer.AirOnly;
                return WeaponLayer.None;
            }
        }

        public UnitSpec(
            UnitKind kind, RaceKind race, string shortName, string fullName,
            UnitKind producer, RoleBucket role,
            int costA, int costB, int trainTicks, int spawnCount,
            int maxHp, int maxShield, int maxEnergy, int armor, int armorUpg,
            UnitSize size, int radiusMm, int speedMm, int turnRate,
            bool isFlying, bool isBio,
            int gDmg, int gUpg, DamageType gType, int gRange, int gCd,
            int aDmg, int aUpg, DamageType aType, int aRange, int aCd,
            int minRange = 0,
            SplashKind splash = SplashKind.None, int splashRadius = 0,
            bool usesProj = false, ProjectileKind proj = ProjectileKind.DragoonBolt,
            bool isSuicide = false, bool canStim = false, bool canSiege = false, bool canBurrow = false,
            bool isMedic = false, bool hasMines = false, bool hasYamato = false,
            bool hasStorm = false, bool hasPlague = false, bool isCarrier = false,
            float cr = 0.5f, float cg = 0.75f, float cb = 1f)
        {
            Kind = kind; Race = race; ShortName = shortName; FullName = fullName;
            ProducerBuilding = producer; Role = role;
            CostA = costA; CostB = costB; TrainTicks = trainTicks; SpawnCount = spawnCount;
            MaxHp = maxHp; MaxShield = maxShield; MaxEnergy = maxEnergy;
            Armor = armor; ArmorPerUpgrade = armorUpg;
            Size = size; RadiusMm = radiusMm; SpeedPerTickMm = speedMm; TurnRateDeg = turnRate;
            IsFlying = isFlying; IsBio = isBio;
            GroundDamage = gDmg; GroundDamagePerUpgrade = gUpg; GroundDamageType = gType; GroundRangeMm = gRange; GroundCooldownTicks = gCd;
            AirDamage = aDmg; AirDamagePerUpgrade = aUpg; AirDamageType = aType; AirRangeMm = aRange; AirCooldownTicks = aCd;
            MinRangeMm = minRange; Splash = splash; SplashRadiusMm = splashRadius;
            UsesProjectile = usesProj; Projectile = proj;
            IsSuicide = isSuicide; CanStim = canStim; CanSiege = canSiege; CanBurrow = canBurrow;
            IsMedic = isMedic; HasMines = hasMines; HasYamato = hasYamato;
            HasStorm = hasStorm; HasPlague = hasPlague; IsCarrier = isCarrier;
            ColorR = cr; ColorG = cg; ColorB = cb;
        }
    }

    public static class StarCraftSpecs
    {
        public const int MaxPlayers = 8;
        public const int MaxMixSlots = 8;

        // ── 시즈 탱크 시즈 모드 상수 ──
        public const int SiegeDamage = 70;
        public const int SiegeDamagePerUpgrade = 5;
        public const int SiegeRangeMm = 21_500;
        public const int SiegeMinRangeMm = 4_200;
        public const int SiegeCooldownTicks = 62; // 3.1초 (스타 브루드워 시즈모드 정통 공속)
        public const int SiegeSplashRadiusMm = 4_200;
        public const int MorphDurationTicks = 45; // 2.25초 (시즈/버로우 변신 시간)

        // ── 스팀팩 상수 ──
        public const int StimHpCost = 10;
        public const int StimDurationTicks = 160; // 8.0초

        // ── 스파이더 마인 / 캐리어 / 마법 상수 ──
        public const int SpiderMineDamage = 125;
        public const int SpiderMineTriggerMm = 5_600;
        public const int SpiderMineSplashMm = 4_500;
        public const int YamatoEnergyCost = 1500; // 150
        public const int YamatoDamage = 260;
        public const int YamatoRangeMm = 17_000;
        public const int StormEnergyCost = 750;   // 75
        public const int StormRangeMm = 15_500;
        public const int StormRadiusMm = 5_500;
        public const int StormDurationTicks = 80;
        public const int StormPulseInterval = 10;
        public const int StormDamagePerPulse = 14;
        public const int PlagueEnergyCost = 1000; // 100
        public const int PlagueRangeMm = 15_500;
        public const int PlagueRadiusMm = 6_000;
        public const int PlagueDurationTicks = 240;
        public const int CarrierMaxInterceptors = 6;

        public static readonly UnitKind[] TerranCombat =
        {
            UnitKind.Marine, UnitKind.Firebat, UnitKind.Medic,
            UnitKind.Vulture, UnitKind.SiegeTank, UnitKind.Goliath,
            UnitKind.Wraith, UnitKind.Battlecruiser,
        };

        public static readonly UnitKind[] ProtossCombat =
        {
            UnitKind.Zealot, UnitKind.Dragoon, UnitKind.HighTemplar,
            UnitKind.Archon, UnitKind.Reaver,
            UnitKind.Corsair, UnitKind.Carrier,
        };

        public static readonly UnitKind[] ZergCombat =
        {
            UnitKind.Zergling, UnitKind.Hydralisk,
            UnitKind.Lurker, UnitKind.Ultralisk, UnitKind.Defiler,
            UnitKind.Mutalisk, UnitKind.Guardian, UnitKind.Scourge,
        };

        public static UnitKind[] GetRaceCombatUnits(RaceKind race)
        {
            switch (race)
            {
                case RaceKind.Protoss: return ProtossCombat;
                case RaceKind.Zerg: return ZergCombat;
                default: return TerranCombat;
            }
        }

        public static RaceKind GetDefaultRaceForPlayer(int playerId)
        {
            // 8인 FFA에서 테란·프로토스·저그 골고루 대전 (P1=테란 기본, P2=프로토스, P3=저그 ...)
            switch ((Math.Max(1, playerId) - 1) % 3)
            {
                case 0: return RaceKind.Terran;
                case 1: return RaceKind.Protoss;
                default: return RaceKind.Zerg;
            }
        }

        public static string GetRaceKoreanName(RaceKind race)
        {
            switch (race)
            {
                case RaceKind.Protoss: return "프로토스";
                case RaceKind.Zerg: return "저그";
                default: return "테란";
            }
        }

        public static string GetBuildingName(UnitKind kind, RaceKind race)
        {
            switch (kind)
            {
                case UnitKind.Base:
                    return race == RaceKind.Protoss ? "넥서스" : (race == RaceKind.Zerg ? "해처리" : "커맨드센터");
                case UnitKind.Barracks:
                    return race == RaceKind.Protoss ? "게이트웨이" : (race == RaceKind.Zerg ? "스포닝풀" : "배럭");
                case UnitKind.Factory:
                    return race == RaceKind.Protoss ? "로보틱스" : (race == RaceKind.Zerg ? "진화굴" : "팩토리");
                case UnitKind.Starport:
                    return race == RaceKind.Protoss ? "스타게이트" : (race == RaceKind.Zerg ? "스파이어" : "스타포트");
                case UnitKind.Turret:
                    return race == RaceKind.Protoss ? "포톤캐논" : (race == RaceKind.Zerg ? "방어콜로니" : "미사일터렛");
                default:
                    return kind.ToString();
            }
        }

        public static string GetWorkerName(RaceKind race)
            => race == RaceKind.Protoss ? "프로브" : (race == RaceKind.Zerg ? "드론" : "SCV");

        /// <summary>스타크래프트 브루드워 크기 × 공격타입 배율(%, 100% 정수 결정론).</summary>
        public static int GetDamageTypeMultiplierPct(DamageType dmgType, UnitSize targetSize)
        {
            switch (dmgType)
            {
                case DamageType.Concussive:
                    return targetSize == UnitSize.Small ? 100 : (targetSize == UnitSize.Medium ? 50 : 25);
                case DamageType.Explosive:
                    return targetSize == UnitSize.Small ? 50 : (targetSize == UnitSize.Medium ? 75 : 100);
                default:
                    return 100;
            }
        }

        // ── 모든 유닛 정적 스펙 테이블 (Zero-GC 인덱스 조회) ──
        private static readonly UnitSpec[] _specs = BuildSpecs();

        private static UnitSpec[] BuildSpecs()
        {
            var arr = new UnitSpec[48];

            // ── 테란 전투 유닛 (스타 브루드워 Fastest 정통 생산시간·이속·공속) ──
            arr[(int)UnitKind.Marine] = new UnitSpec(
                UnitKind.Marine, RaceKind.Terran, "마린", "마린",
                UnitKind.Barracks, RoleBucket.Frontline,
                costA: 50, costB: 0, trainTicks: 300, spawnCount: 1,
                maxHp: 40, maxShield: 0, maxEnergy: 0, armor: 0, armorUpg: 1,
                UnitSize.Small, radiusMm: 680, speedMm: 245, turnRate: 24, isFlying: false, isBio: true,
                gDmg: 6, gUpg: 1, DamageType.Normal, gRange: 8_200, gCd: 13,
                aDmg: 6, aUpg: 1, DamageType.Normal, aRange: 8_200, aCd: 13,
                canStim: true, cr: 0.36f, cg: 0.68f, cb: 1.0f);

            arr[(int)UnitKind.Firebat] = new UnitSpec(
                UnitKind.Firebat, RaceKind.Terran, "파뱃", "파이어뱃",
                UnitKind.Barracks, RoleBucket.Frontline,
                costA: 50, costB: 25, trainTicks: 300, spawnCount: 1,
                maxHp: 50, maxShield: 0, maxEnergy: 0, armor: 1, armorUpg: 1,
                UnitSize.Small, radiusMm: 740, speedMm: 245, turnRate: 22, isFlying: false, isBio: true,
                gDmg: 16, gUpg: 2, DamageType.Concussive, gRange: 3_600, gCd: 19,
                aDmg: 0, aUpg: 0, DamageType.Normal, aRange: 0, aCd: 0,
                splash: SplashKind.Line, splashRadius: 4_800,
                canStim: true, cr: 0.98f, cg: 0.48f, cb: 0.22f);

            arr[(int)UnitKind.Medic] = new UnitSpec(
                UnitKind.Medic, RaceKind.Terran, "메딕", "메딕",
                UnitKind.Barracks, RoleBucket.Frontline,
                costA: 50, costB: 25, trainTicks: 360, spawnCount: 1,
                maxHp: 60, maxShield: 0, maxEnergy: 2000, armor: 1, armorUpg: 1,
                UnitSize.Small, radiusMm: 700, speedMm: 245, turnRate: 22, isFlying: false, isBio: true,
                gDmg: 0, gUpg: 0, DamageType.Normal, gRange: 0, gCd: 0,
                aDmg: 0, aUpg: 0, DamageType.Normal, aRange: 0, aCd: 0,
                isMedic: true, cr: 0.96f, cg: 0.96f, cb: 0.98f);

            arr[(int)UnitKind.Vulture] = new UnitSpec(
                UnitKind.Vulture, RaceKind.Terran, "벌처", "벌처",
                UnitKind.Factory, RoleBucket.Ranged,
                costA: 75, costB: 0, trainTicks: 360, spawnCount: 1,
                maxHp: 80, maxShield: 0, maxEnergy: 0, armor: 0, armorUpg: 1,
                UnitSize.Medium, radiusMm: 820, speedMm: 390, turnRate: 20, isFlying: false, isBio: false,
                gDmg: 20, gUpg: 2, DamageType.Concussive, gRange: 9_600, gCd: 25,
                aDmg: 0, aUpg: 0, DamageType.Normal, aRange: 0, aCd: 0,
                hasMines: true, cr: 0.96f, cg: 0.80f, cb: 0.24f);

            arr[(int)UnitKind.SiegeTank] = new UnitSpec(
                UnitKind.SiegeTank, RaceKind.Terran, "탱크", "시즈탱크",
                UnitKind.Factory, RoleBucket.Ranged,
                costA: 150, costB: 100, trainTicks: 600, spawnCount: 1,
                maxHp: 150, maxShield: 0, maxEnergy: 0, armor: 1, armorUpg: 1,
                UnitSize.Large, radiusMm: 1_120, speedMm: 185, turnRate: 12, isFlying: false, isBio: false,
                gDmg: 30, gUpg: 3, DamageType.Explosive, gRange: 12_200, gCd: 31,
                aDmg: 0, aUpg: 0, DamageType.Normal, aRange: 0, aCd: 0,
                canSiege: true, cr: 0.78f, cg: 0.46f, cb: 1.0f);

            arr[(int)UnitKind.Goliath] = new UnitSpec(
                UnitKind.Goliath, RaceKind.Terran, "골리", "골리앗",
                UnitKind.Factory, RoleBucket.Ranged,
                costA: 100, costB: 50, trainTicks: 480, spawnCount: 1,
                maxHp: 125, maxShield: 0, maxEnergy: 0, armor: 1, armorUpg: 1,
                UnitSize.Large, radiusMm: 950, speedMm: 235, turnRate: 16, isFlying: false, isBio: false,
                gDmg: 12, gUpg: 1, DamageType.Normal, gRange: 9_600, gCd: 19,
                aDmg: 20, aUpg: 4, DamageType.Explosive, aRange: 14_500, aCd: 19,
                usesProj: true, proj: ProjectileKind.Missile,
                cr: 0.22f, cg: 0.88f, cb: 0.96f);

            arr[(int)UnitKind.Wraith] = new UnitSpec(
                UnitKind.Wraith, RaceKind.Terran, "레이", "레이스",
                UnitKind.Starport, RoleBucket.AirSpecial,
                costA: 150, costB: 100, trainTicks: 700, spawnCount: 1,
                maxHp: 120, maxShield: 0, maxEnergy: 0, armor: 0, armorUpg: 1,
                UnitSize.Large, radiusMm: 920, speedMm: 345, turnRate: 18, isFlying: true, isBio: false,
                gDmg: 8, gUpg: 1, DamageType.Normal, gRange: 9_600, gCd: 25,
                aDmg: 20, aUpg: 2, DamageType.Explosive, aRange: 10_500, aCd: 20,
                usesProj: true, proj: ProjectileKind.Missile,
                cr: 0.40f, cg: 0.96f, cb: 0.62f);

            arr[(int)UnitKind.Battlecruiser] = new UnitSpec(
                UnitKind.Battlecruiser, RaceKind.Terran, "배틀", "배틀크루저",
                UnitKind.Starport, RoleBucket.AirSpecial,
                costA: 400, costB: 300, trainTicks: 1400, spawnCount: 1,
                maxHp: 500, maxShield: 0, maxEnergy: 2000, armor: 3, armorUpg: 1,
                UnitSize.Large, radiusMm: 1_350, speedMm: 175, turnRate: 10, isFlying: true, isBio: false,
                gDmg: 25, gUpg: 3, DamageType.Normal, gRange: 11_500, gCd: 25,
                aDmg: 25, aUpg: 3, DamageType.Normal, aRange: 11_500, aCd: 25,
                hasYamato: true, cr: 1.0f, cg: 0.78f, cb: 0.24f);

            // ── 프로토스 전투 유닛 (전 유닛 쉴드 보유!) ──
            arr[(int)UnitKind.Zealot] = new UnitSpec(
                UnitKind.Zealot, RaceKind.Protoss, "질럿", "질럿",
                UnitKind.Barracks, RoleBucket.Frontline,
                costA: 100, costB: 0, trainTicks: 480, spawnCount: 1,
                maxHp: 100, maxShield: 60, maxEnergy: 0, armor: 1, armorUpg: 1,
                UnitSize.Small, radiusMm: 780, speedMm: 270, turnRate: 24, isFlying: false, isBio: true,
                gDmg: 16, gUpg: 2, DamageType.Normal, gRange: 2_600, gCd: 18,
                aDmg: 0, aUpg: 0, DamageType.Normal, aRange: 0, aCd: 0,
                cr: 0.98f, cg: 0.80f, cb: 0.24f);

            arr[(int)UnitKind.Dragoon] = new UnitSpec(
                UnitKind.Dragoon, RaceKind.Protoss, "드라", "드라군",
                UnitKind.Barracks, RoleBucket.Ranged,
                costA: 125, costB: 50, trainTicks: 600, spawnCount: 1,
                maxHp: 100, maxShield: 80, maxEnergy: 0, armor: 1, armorUpg: 1,
                UnitSize.Large, radiusMm: 1_020, speedMm: 245, turnRate: 18, isFlying: false, isBio: false,
                gDmg: 20, gUpg: 2, DamageType.Explosive, gRange: 10_800, gCd: 25,
                aDmg: 20, aUpg: 2, DamageType.Explosive, aRange: 10_800, aCd: 25,
                usesProj: true, proj: ProjectileKind.DragoonBolt,
                cr: 0.24f, cg: 0.82f, cb: 1.0f);

            arr[(int)UnitKind.HighTemplar] = new UnitSpec(
                UnitKind.HighTemplar, RaceKind.Protoss, "하템", "하이템플러",
                UnitKind.Barracks, RoleBucket.AirSpecial,
                costA: 50, costB: 150, trainTicks: 600, spawnCount: 1,
                maxHp: 40, maxShield: 40, maxEnergy: 2000, armor: 0, armorUpg: 1,
                UnitSize.Small, radiusMm: 740, speedMm: 220, turnRate: 22, isFlying: false, isBio: true,
                gDmg: 0, gUpg: 0, DamageType.Spell, gRange: 0, gCd: 0,
                aDmg: 0, aUpg: 0, DamageType.Spell, aRange: 0, aCd: 0,
                hasStorm: true, cr: 0.50f, cg: 0.96f, cb: 1.0f);

            arr[(int)UnitKind.Archon] = new UnitSpec(
                UnitKind.Archon, RaceKind.Protoss, "아콘", "아콘",
                UnitKind.Factory, RoleBucket.Frontline,
                costA: 100, costB: 300, trainTicks: 720, spawnCount: 1,
                maxHp: 10, maxShield: 350, maxEnergy: 0, armor: 0, armorUpg: 1,
                UnitSize.Large, radiusMm: 1_080, speedMm: 255, turnRate: 20, isFlying: false, isBio: false,
                gDmg: 30, gUpg: 3, DamageType.Normal, gRange: 5_200, gCd: 19,
                aDmg: 30, aUpg: 3, DamageType.Normal, aRange: 5_200, aCd: 19,
                splash: SplashKind.Radial, splashRadius: 3_500,
                cr: 0.62f, cg: 0.88f, cb: 1.0f);

            arr[(int)UnitKind.Reaver] = new UnitSpec(
                UnitKind.Reaver, RaceKind.Protoss, "리버", "리버",
                UnitKind.Factory, RoleBucket.Ranged,
                costA: 200, costB: 100, trainTicks: 820, spawnCount: 1,
                maxHp: 100, maxShield: 80, maxEnergy: 0, armor: 0, armorUpg: 1,
                UnitSize.Large, radiusMm: 1_160, speedMm: 130, turnRate: 12, isFlying: false, isBio: false,
                gDmg: 100, gUpg: 10, DamageType.Normal, gRange: 14_500, gCd: 50,
                aDmg: 0, aUpg: 0, DamageType.Normal, aRange: 0, aCd: 0,
                splash: SplashKind.Radial, splashRadius: 4_200,
                usesProj: true, proj: ProjectileKind.Scarab,
                cr: 0.96f, cg: 0.62f, cb: 0.24f);

            arr[(int)UnitKind.Corsair] = new UnitSpec(
                UnitKind.Corsair, RaceKind.Protoss, "커세", "커세어",
                UnitKind.Starport, RoleBucket.AirSpecial,
                costA: 150, costB: 100, trainTicks: 480, spawnCount: 1,
                maxHp: 100, maxShield: 80, maxEnergy: 0, armor: 1, armorUpg: 1,
                UnitSize.Medium, radiusMm: 900, speedMm: 350, turnRate: 20, isFlying: true, isBio: false,
                gDmg: 0, gUpg: 0, DamageType.Normal, gRange: 0, gCd: 0,
                aDmg: 5, aUpg: 1, DamageType.Explosive, aRange: 8_800, aCd: 7,
                splash: SplashKind.Radial, splashRadius: 3_200,
                cr: 0.72f, cg: 0.50f, cb: 1.0f);

            arr[(int)UnitKind.Carrier] = new UnitSpec(
                UnitKind.Carrier, RaceKind.Protoss, "캐리", "캐리어",
                UnitKind.Starport, RoleBucket.AirSpecial,
                costA: 350, costB: 250, trainTicks: 1450, spawnCount: 1,
                maxHp: 300, maxShield: 150, maxEnergy: 0, armor: 4, armorUpg: 1,
                UnitSize.Large, radiusMm: 1_380, speedMm: 175, turnRate: 10, isFlying: true, isBio: false,
                gDmg: 0, gUpg: 0, DamageType.Normal, gRange: 15_500, gCd: 20,
                aDmg: 0, aUpg: 0, DamageType.Normal, aRange: 15_500, aCd: 20,
                isCarrier: true, cr: 1.0f, cg: 0.88f, cb: 0.34f);

            // ── 저그 전투 유닛 (전 유닛 자연 체력 재생!) ──
            arr[(int)UnitKind.Zergling] = new UnitSpec(
                UnitKind.Zergling, RaceKind.Zerg, "저글", "저글링",
                UnitKind.Barracks, RoleBucket.Frontline,
                costA: 50, costB: 0, trainTicks: 340, spawnCount: 2, // 2기 동시 부화!
                maxHp: 35, maxShield: 0, maxEnergy: 0, armor: 0, armorUpg: 1,
                UnitSize.Small, radiusMm: 620, speedMm: 340, turnRate: 28, isFlying: false, isBio: true,
                gDmg: 5, gUpg: 1, DamageType.Normal, gRange: 2_500, gCd: 7,
                aDmg: 0, aUpg: 0, DamageType.Normal, aRange: 0, aCd: 0,
                cr: 0.88f, cg: 0.42f, cb: 0.96f);

            arr[(int)UnitKind.Hydralisk] = new UnitSpec(
                UnitKind.Hydralisk, RaceKind.Zerg, "히드", "히드라리스크",
                UnitKind.Barracks, RoleBucket.Ranged,
                costA: 75, costB: 25, trainTicks: 340, spawnCount: 1,
                maxHp: 80, maxShield: 0, maxEnergy: 0, armor: 0, armorUpg: 1,
                UnitSize.Medium, radiusMm: 780, speedMm: 245, turnRate: 22, isFlying: false, isBio: true,
                gDmg: 10, gUpg: 1, DamageType.Explosive, gRange: 9_200, gCd: 13,
                aDmg: 10, aUpg: 1, DamageType.Explosive, aRange: 9_200, aCd: 13,
                cr: 0.32f, cg: 0.92f, cb: 0.48f);

            arr[(int)UnitKind.Lurker] = new UnitSpec(
                UnitKind.Lurker, RaceKind.Zerg, "러커", "러커",
                UnitKind.Factory, RoleBucket.Ranged,
                costA: 125, costB: 125, trainTicks: 540, spawnCount: 1,
                maxHp: 125, maxShield: 0, maxEnergy: 0, armor: 1, armorUpg: 1,
                UnitSize.Medium, radiusMm: 920, speedMm: 250, turnRate: 18, isFlying: false, isBio: true,
                gDmg: 20, gUpg: 2, DamageType.Normal, gRange: 12_200, gCd: 30,
                aDmg: 0, aUpg: 0, DamageType.Normal, aRange: 0, aCd: 0,
                splash: SplashKind.Line, splashRadius: 12_200,
                canBurrow: true, cr: 0.96f, cg: 0.36f, cb: 0.52f);

            arr[(int)UnitKind.Ultralisk] = new UnitSpec(
                UnitKind.Ultralisk, RaceKind.Zerg, "울트", "울트라리스크",
                UnitKind.Factory, RoleBucket.Frontline,
                costA: 200, costB: 200, trainTicks: 720, spawnCount: 1,
                maxHp: 400, maxShield: 0, maxEnergy: 0, armor: 1, armorUpg: 2, // 키틴질 장갑 +2/업!
                UnitSize.Large, radiusMm: 1_250, speedMm: 270, turnRate: 16, isFlying: false, isBio: true,
                gDmg: 20, gUpg: 3, DamageType.Normal, gRange: 2_900, gCd: 15,
                aDmg: 0, aUpg: 0, DamageType.Normal, aRange: 0, aCd: 0,
                cr: 0.98f, cg: 0.56f, cb: 0.22f);

            arr[(int)UnitKind.Defiler] = new UnitSpec(
                UnitKind.Defiler, RaceKind.Zerg, "디파", "디파일러",
                UnitKind.Factory, RoleBucket.AirSpecial,
                costA: 50, costB: 150, trainTicks: 600, spawnCount: 1,
                maxHp: 80, maxShield: 0, maxEnergy: 2000, armor: 1, armorUpg: 1,
                UnitSize.Medium, radiusMm: 860, speedMm: 230, turnRate: 20, isFlying: false, isBio: true,
                gDmg: 0, gUpg: 0, DamageType.Spell, gRange: 0, gCd: 0,
                aDmg: 0, aUpg: 0, DamageType.Spell, aRange: 0, aCd: 0,
                hasPlague: true, cr: 0.66f, cg: 0.96f, cb: 0.28f);

            arr[(int)UnitKind.Mutalisk] = new UnitSpec(
                UnitKind.Mutalisk, RaceKind.Zerg, "뮤탈", "뮤탈리스크",
                UnitKind.Starport, RoleBucket.AirSpecial,
                costA: 100, costB: 100, trainTicks: 480, spawnCount: 1,
                maxHp: 120, maxShield: 0, maxEnergy: 0, armor: 0, armorUpg: 1,
                UnitSize.Small, radiusMm: 820, speedMm: 345, turnRate: 22, isFlying: true, isBio: true,
                gDmg: 9, gUpg: 1, DamageType.Normal, gRange: 7_400, gCd: 25,
                aDmg: 9, aUpg: 1, DamageType.Normal, aRange: 7_400, aCd: 25,
                splash: SplashKind.Bounce3, splashRadius: 6_000,
                usesProj: true, proj: ProjectileKind.BounceGlaive,
                cr: 0.78f, cg: 0.38f, cb: 0.98f);

            arr[(int)UnitKind.Guardian] = new UnitSpec(
                UnitKind.Guardian, RaceKind.Zerg, "가디", "가디언",
                UnitKind.Starport, RoleBucket.AirSpecial,
                costA: 150, costB: 200, trainTicks: 700, spawnCount: 1,
                maxHp: 150, maxShield: 0, maxEnergy: 0, armor: 2, armorUpg: 1,
                UnitSize.Large, radiusMm: 1_100, speedMm: 175, turnRate: 12, isFlying: true, isBio: true,
                gDmg: 20, gUpg: 2, DamageType.Normal, gRange: 15_000, gCd: 26,
                aDmg: 0, aUpg: 0, DamageType.Normal, aRange: 0, aCd: 0,
                usesProj: true, proj: ProjectileKind.GuardianAcid,
                cr: 0.96f, cg: 0.30f, cb: 0.30f);

            arr[(int)UnitKind.Scourge] = new UnitSpec(
                UnitKind.Scourge, RaceKind.Zerg, "스커", "스커지",
                UnitKind.Starport, RoleBucket.AirSpecial,
                costA: 25, costB: 75, trainTicks: 360, spawnCount: 2, // 2기 동시 부화!
                maxHp: 25, maxShield: 0, maxEnergy: 0, armor: 0, armorUpg: 1,
                UnitSize.Small, radiusMm: 620, speedMm: 385, turnRate: 26, isFlying: true, isBio: true,
                gDmg: 0, gUpg: 0, DamageType.Normal, gRange: 0, gCd: 0,
                aDmg: 110, aUpg: 0, DamageType.Explosive, aRange: 2_200, aCd: 10,
                isSuicide: true, cr: 1.0f, cg: 0.42f, cb: 0.68f);

            // ── 서브 엔티티: 스파이더 마인 · 인터셉터 ──
            arr[(int)UnitKind.SpiderMine] = new UnitSpec(
                UnitKind.SpiderMine, RaceKind.Terran, "마인", "스파이더 마인",
                UnitKind.Factory, RoleBucket.Ranged,
                costA: 0, costB: 0, trainTicks: 10, spawnCount: 1,
                maxHp: 20, maxShield: 0, maxEnergy: 0, armor: 0, armorUpg: 0,
                UnitSize.Small, radiusMm: 450, speedMm: 460, turnRate: 30, isFlying: false, isBio: false,
                gDmg: SpiderMineDamage, gUpg: 0, DamageType.Explosive, gRange: 1_900, gCd: 10,
                aDmg: 0, aUpg: 0, DamageType.Normal, aRange: 0, aCd: 0,
                splash: SplashKind.Radial, splashRadius: SpiderMineSplashMm,
                isSuicide: true, cr: 1.0f, cg: 0.50f, cb: 0.15f);

            arr[(int)UnitKind.Interceptor] = new UnitSpec(
                UnitKind.Interceptor, RaceKind.Protoss, "인터", "인터셉터",
                UnitKind.Starport, RoleBucket.AirSpecial,
                costA: 0, costB: 0, trainTicks: 160, spawnCount: 1,
                maxHp: 40, maxShield: 40, maxEnergy: 0, armor: 0, armorUpg: 1,
                UnitSize.Small, radiusMm: 420, speedMm: 500, turnRate: 32, isFlying: true, isBio: false,
                gDmg: 6, gUpg: 1, DamageType.Normal, gRange: 4_200, gCd: 22,
                aDmg: 6, aUpg: 1, DamageType.Normal, aRange: 4_200, aCd: 22,
                cr: 1.0f, cg: 0.90f, cb: 0.40f);

            return arr;
        }

        public static bool HasCombatSpec(UnitKind kind)
        {
            int idx = (int)kind;
            return idx >= 10 && idx < _specs.Length && _specs[idx].Kind == kind;
        }

        public static ref readonly UnitSpec GetSpec(UnitKind kind)
        {
            int idx = (int)kind;
            if (idx >= 0 && idx < _specs.Length && _specs[idx].Kind == kind)
                return ref _specs[idx];
            return ref _specs[(int)UnitKind.Marine];
        }

        public static bool IsSubEntity(UnitKind kind)
            => kind == UnitKind.SpiderMine || kind == UnitKind.Interceptor;

        public static bool IsPlayableCombatUnit(UnitKind kind)
            => HasCombatSpec(kind) && !IsSubEntity(kind);

        public static bool IsFlying(UnitKind kind)
            => HasCombatSpec(kind) && _specs[(int)kind].IsFlying;

        public static int GetRaceCombatSlotIndex(RaceKind race, UnitKind kind)
        {
            var list = GetRaceCombatUnits(race);
            for (int i = 0; i < list.Length; i++)
                if (list[i] == kind) return i;
            return -1;
        }

        public static void GetBuildingStats(UnitKind kind, RaceKind race, out int hp, out int shield, out int armor, out int gDmg, out int aDmg, out int range, out int cd, out DamageType dType)
        {
            gDmg = 0; aDmg = 0; range = 0; cd = 0; dType = DamageType.Normal;
            switch (kind)
            {
                case UnitKind.Base:
                    armor = 1;
                    if (race == RaceKind.Protoss) { hp = 750; shield = 750; }
                    else if (race == RaceKind.Zerg) { hp = 1250; shield = 0; }
                    else { hp = 1500; shield = 0; }
                    break;
                case UnitKind.Barracks:
                    armor = 1;
                    if (race == RaceKind.Protoss) { hp = 500; shield = 500; }
                    else if (race == RaceKind.Zerg) { hp = 750; shield = 0; }
                    else { hp = 1000; shield = 0; }
                    break;
                case UnitKind.Factory:
                    armor = 1;
                    if (race == RaceKind.Protoss) { hp = 450; shield = 450; }
                    else if (race == RaceKind.Zerg) { hp = 850; shield = 0; }
                    else { hp = 1250; shield = 0; }
                    break;
                case UnitKind.Starport:
                    armor = 1;
                    if (race == RaceKind.Protoss) { hp = 600; shield = 600; }
                    else if (race == RaceKind.Zerg) { hp = 600; shield = 0; }
                    else { hp = 1300; shield = 0; }
                    break;
                case UnitKind.Turret:
                    armor = 0;
                    if (race == RaceKind.Protoss)
                    {
                        // 포톤 캐논: 지·공 양용
                        hp = 100; shield = 100; gDmg = 20; aDmg = 20; range = 13_000; cd = 16; dType = DamageType.Normal;
                    }
                    else if (race == RaceKind.Zerg)
                    {
                        // 성큰+스포어 통합 방어 콜로니: 대지 강력한 폭발 40 / 대공 15
                        hp = 300; shield = 0; gDmg = 36; aDmg = 15; range = 13_000; cd = 22; dType = DamageType.Explosive;
                    }
                    else
                    {
                        // 테란 미사일 터렛: 대공 전용 폭발 20 장사거리 (방어 보조로 약한 대지 12도 허용하면 초반 러시 방어력 확보 → 정통: 대공 24 + 방어벙커 대지 14!)
                        hp = 250; shield = 0; gDmg = 14; aDmg = 24; range = 13_500; cd = 14; dType = DamageType.Explosive;
                    }
                    break;
                default:
                    hp = 500; shield = 0; armor = 1;
                    break;
            }
        }

        public static void GetWorkerStats(RaceKind race, out int hp, out int shield, out int armor, out int dmg)
        {
            armor = 0; dmg = 5;
            if (race == RaceKind.Protoss) { hp = 20; shield = 20; }
            else if (race == RaceKind.Zerg) { hp = 40; shield = 0; }
            else { hp = 60; shield = 0; }
        }

        public static string GetSizeKoreanName(UnitSize size)
            => size == UnitSize.Small ? "소형" : (size == UnitSize.Medium ? "중형" : "대형");

        public static string GetDamageTypeKoreanName(DamageType dt)
        {
            switch (dt)
            {
                case DamageType.Concussive: return "진동";
                case DamageType.Explosive: return "폭발";
                case DamageType.Spell: return "스펠";
                default: return "일반";
            }
        }

        public static string GetUnitGimmickSummary(UnitKind kind, RaceKind race, bool isSieged, bool isBurrowed, int minesLeft)
        {
            switch (kind)
            {
                case UnitKind.Base:
                    return "자원 반납 · 일꾼 자동 생성 (13.5초/1기)";
                case UnitKind.Barracks:
                    return race == RaceKind.Protoss ? "1티어 생산 (질럿·드라군·하템)" : (race == RaceKind.Zerg ? "1티어 생산 (저글링·히드라)" : "1티어 생산 (마린·파이어뱃·메딕)");
                case UnitKind.Factory:
                    return race == RaceKind.Protoss ? "2티어 생산 (아콘·리버)" : (race == RaceKind.Zerg ? "2티어 생산 (러커·울트라·디파일러)" : "2티어 생산 (벌처·탱크·골리앗)");
                case UnitKind.Starport:
                    return race == RaceKind.Protoss ? "공중 생산 (커세어·캐리어)" : (race == RaceKind.Zerg ? "공중 생산 (뮤탈·가디언·스커지)" : "공중 생산 (레이스·배틀크루저)");
                case UnitKind.Turret:
                    return race == RaceKind.Protoss ? "고정 방어 · 지/공 양용 + 쉴드" : (race == RaceKind.Zerg ? "고정 방어 · 대지 고화력 + 대공" : "고정 방어 · 대공 특화 미사일");
                case UnitKind.Worker:
                    return "미네랄·가스 채집 및 건물 건설";
                case UnitKind.Marine:
                    return "[D] 스팀팩 (HP-10 · 공속/이속↑) · 공업 시 사거리+";
                case UnitKind.Firebat:
                    return "[D] 스팀팩 · 근접 직선 화염 스플래시 (소형 100%)";
                case UnitKind.Medic:
                    return "생체 아군 자동 힐링 (에너지 소모)";
                case UnitKind.Vulture:
                    return $"[D] 스파이더 마인 매설 (잔여 {minesLeft}발 · 초고속)";
                case UnitKind.SiegeTank:
                    return isSieged
                        ? "[D] 시즈 해제 · 원형 광역 70 (최소사거리 4.2m)"
                        : "[D] 시즈모드 전환 (장사거리 21.5m · 원형 스플래시)";
                case UnitKind.Goliath:
                    return "대공 장사거리 폭발 미사일 (공업 +4)";
                case UnitKind.Wraith:
                    return "고속 공중 전투기 · 대공 폭발 미사일";
                case UnitKind.Battlecruiser:
                    return "[D] 야마토 포 (에너지 150 · 260 스펠 투사체)";
                case UnitKind.Zealot:
                    return "쉴드 자동 재생 · 고속 근접 돌격 (일반 16)";
                case UnitKind.Dragoon:
                    return "쉴드 자동 재생 · 지/공 양용 폭발 위상탄";
                case UnitKind.HighTemplar:
                    return "[D] 사이오닉 스톰 (에너지 75 · 광역 지속 스펠)";
                case UnitKind.Archon:
                    return "초고쉴드 350 · 지/공 원형 스플래시 (30)";
                case UnitKind.Reaver:
                    return "스캐럽 유도 투사체 · 대지 100 원형 스플래시";
                case UnitKind.Corsair:
                    return "고속 대공 전용 · 공중 원형 스플래시";
                case UnitKind.Carrier:
                    return "인터셉터 최대 6기 자동 생산 · 선회 출격";
                case UnitKind.Zergling:
                    return "저그 자연 재생 · 1회 생산 2기 동시 부화 · 초고속";
                case UnitKind.Hydralisk:
                    return "저그 자연 재생 · 지/공 만능 폭발 원거리";
                case UnitKind.Lurker:
                    return isBurrowed
                        ? "[D] 버로우 해제 · 직선 관통 가시 스플래시"
                        : "[D] 버로우 매복 (매복 시 직선 관통 가시 공격)";
                case UnitKind.Ultralisk:
                    return "초고체력 400 · 방업 +2 키틴질 장갑 근접 탱커";
                case UnitKind.Defiler:
                    return "[D] 플레이그 (에너지 100 · 광역 지속 출혈→HP 1)";
                case UnitKind.Mutalisk:
                    return "고속 공중 · 3단 튕김 글레이브 웜 (9→3→1)";
                case UnitKind.Guardian:
                    return "공중 초장거리 대지 포격 (15m)";
                case UnitKind.Scourge:
                    return "1회 생산 2기 동시 부화 · 대공 110 자폭";
                case UnitKind.SpiderMine:
                    return "지상 적 접근 시 추격 자폭 (125 폭발 스플래시)";
                case UnitKind.Interceptor:
                    return "캐리어 소속 소형 공중 드론 (지/공 사격)";
                default:
                    return "";
            }
        }
    }
}
