namespace LockstepKit.Simulation.Deterministic
{
    /// <summary>
    /// 플랫폼/런타임 무관 결정론적 해시 유틸리티 (FNV-1a).
    /// string.GetHashCode() 대신 사용합니다.
    /// </summary>
    public static class DeterministicHash
    {
        public const uint FnvOffsetBasis = 2166136261u;
        public const uint FnvPrime = 16777619u;

        public static uint HashString(string s)
        {
            uint hash = FnvOffsetBasis;
            if (s != null)
            {
                for (int i = 0; i < s.Length; i++)
                {
                    hash ^= s[i];
                    hash *= FnvPrime;
                }
            }
            return hash;
        }

        public static int Combine(int hash, int value) => unchecked(hash * 31 + value);
        public static int CombineString(int hash, string s) => unchecked(hash * 31 + (int)HashString(s));
    }
}
