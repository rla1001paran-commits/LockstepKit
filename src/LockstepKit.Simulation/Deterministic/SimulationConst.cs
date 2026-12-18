namespace LockstepKit.Simulation.Deterministic
{
    /// <summary>
    /// 시뮬레이션 결정론 상수 단일 정의.
    /// </summary>
    public static class SimulationConst
    {
        /// <summary>틱 레이트 (Hz). 초당 시뮬레이션 스텝 수.</summary>
        public const float TickRate = 20f;

        /// <summary>밀리미터 고정소수점 스케일 (1 unit = 1000 mm).</summary>
        public const int MmScale = 1000;

        /// <summary>상태 해시 결합 소수.</summary>
        public const uint HashPrime1 = 73856093;
        public const uint HashPrime2 = 19349663;
        public const uint HashPrime3 = 83492791;
    }
}
