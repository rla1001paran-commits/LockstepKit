#if DEBUG
using System;

namespace LockstepKit.Playtest.Balancing
{
    internal enum AiPersonaKind : byte
    {
        Balanced = 0,
        AggressiveRush = 1,
        MacroExpand = 2,
        TechAirFocus = 3,
        HeavyGround = 4,
    }

    internal readonly struct AiPersonaProfile
    {
        public readonly bool Active;
        public readonly AiPersonaKind Kind;
        public readonly string Name;
        public readonly int GasWorkerDelta;
        public readonly int WorkersPerBaseDelta;
        public readonly int NaturalMinCombat;
        public readonly int NaturalFallbackTick;
        public readonly int ThirdFallbackTick;
        public readonly int FactoryTick;
        public readonly int StarportTick;
        public readonly int WaveSizeDelta;
        public readonly int Tier1Bonus;
        public readonly int FactoryBonus;
        public readonly int AirBonus;
        public readonly int CasterBonus;

        public AiPersonaProfile(
            bool active,
            AiPersonaKind kind,
            string name,
            int gasWorkerDelta,
            int workersPerBaseDelta,
            int naturalMinCombat,
            int naturalFallbackTick,
            int thirdFallbackTick,
            int factoryTick,
            int starportTick,
            int waveSizeDelta,
            int tier1Bonus,
            int factoryBonus,
            int airBonus,
            int casterBonus)
        {
            Active = active;
            Kind = kind;
            Name = name;
            GasWorkerDelta = gasWorkerDelta;
            WorkersPerBaseDelta = workersPerBaseDelta;
            NaturalMinCombat = naturalMinCombat;
            NaturalFallbackTick = naturalFallbackTick;
            ThirdFallbackTick = thirdFallbackTick;
            FactoryTick = factoryTick;
            StarportTick = starportTick;
            WaveSizeDelta = waveSizeDelta;
            Tier1Bonus = tier1Bonus;
            FactoryBonus = factoryBonus;
            AirBonus = airBonus;
            CasterBonus = casterBonus;
        }
    }

    internal static class AiPersonaCatalog
    {
        public static readonly AiPersonaKind[] AllPersonas =
        {
            AiPersonaKind.Balanced,
            AiPersonaKind.AggressiveRush,
            AiPersonaKind.MacroExpand,
            AiPersonaKind.TechAirFocus,
            AiPersonaKind.HeavyGround,
        };

        private static readonly AiPersonaProfile[] _profiles =
        {
            // 0: Balanced (표준 밸런스형 — 기존 AI 기준선 동일)
            new AiPersonaProfile(
                active: true, AiPersonaKind.Balanced, "표준운영",
                gasWorkerDelta: 0, workersPerBaseDelta: 0,
                naturalMinCombat: 3, naturalFallbackTick: 1350, thirdFallbackTick: 3800,
                factoryTick: 1900, starportTick: 2400,
                waveSizeDelta: 0, tier1Bonus: 0, factoryBonus: 0, airBonus: 0, casterBonus: 0),

            // 1: AggressiveRush (초반 1티어 압박·러시형)
            new AiPersonaProfile(
                active: true, AiPersonaKind.AggressiveRush, "초반러시",
                gasWorkerDelta: -1, workersPerBaseDelta: -1,
                naturalMinCombat: 8, naturalFallbackTick: 2300, thirdFallbackTick: 4600,
                factoryTick: 2250, starportTick: 3100,
                waveSizeDelta: -4, tier1Bonus: 26, factoryBonus: -6, airBonus: -10, casterBonus: -10),

            // 2: MacroExpand (선확장·고경제·후반 한방 물량형)
            new AiPersonaProfile(
                active: true, AiPersonaKind.MacroExpand, "선확장물량",
                gasWorkerDelta: 1, workersPerBaseDelta: 2,
                naturalMinCombat: 1, naturalFallbackTick: 850, thirdFallbackTick: 2750,
                factoryTick: 1750, starportTick: 2300,
                waveSizeDelta: 3, tier1Bonus: -4, factoryBonus: 12, airBonus: 8, casterBonus: 18),

            // 3: TechAirFocus (패스트 테크·공중 주력형 — 상대 대공 생태계 검증 유발)
            new AiPersonaProfile(
                active: true, AiPersonaKind.TechAirFocus, "공중테크",
                gasWorkerDelta: 2, workersPerBaseDelta: 0,
                naturalMinCombat: 3, naturalFallbackTick: 1400, thirdFallbackTick: 3800,
                factoryTick: 1320, starportTick: 1680,
                waveSizeDelta: -1, tier1Bonus: -16, factoryBonus: 12, airBonus: 44, casterBonus: 20),

            // 4: HeavyGround (메카닉·로보틱스·하이브 중장갑 지상 화력형)
            new AiPersonaProfile(
                active: true, AiPersonaKind.HeavyGround, "중장갑지상",
                gasWorkerDelta: 1, workersPerBaseDelta: 1,
                naturalMinCombat: 3, naturalFallbackTick: 1300, thirdFallbackTick: 3500,
                factoryTick: 1420, starportTick: 2900,
                waveSizeDelta: 1, tier1Bonus: -8, factoryBonus: 36, airBonus: -8, casterBonus: 16),
        };

        public static AiPersonaProfile Get(AiPersonaKind kind)
        {
            int idx = (int)kind;
            if (idx >= 0 && idx < _profiles.Length)
                return _profiles[idx];
            return _profiles[0];
        }
    }
}
#endif
