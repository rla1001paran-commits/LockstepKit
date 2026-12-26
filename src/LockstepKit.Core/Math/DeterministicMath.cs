using System;

namespace LockstepKit.Core
{
    /// <summary>
    /// 크로스플랫폼 완전 결정론적 정수 수학 유틸리티 (부동소수점 <c>float</c>/<c>MathF</c> 비의존).
    /// <para>
    /// - 고정소수점 스케일 <see cref="Scale"/> = 1024 (10비트, 나눗셈을 비트 시프트로 대체 가능)<br/>
    /// - 각도 단위: 1회전(360°) = <see cref="FullCircle"/> (1024, 0..1023)<br/>
    /// - Windows / macOS / Linux / ARM / x64 모든 환경에서 비트 단위로 동일한 결과를 보장합니다.
    /// </para>
    /// </summary>
    public static class DeterministicMath
    {
        /// <summary>고정소수점 삼각함수 스케일 (1.0 == 1024).</summary>
        public const int Scale = 1024;
        public const int ScaleShift = 10;

        /// <summary>1회전(360°) 각도 단위 (1024 = 0..1023).</summary>
        public const int FullCircle = 1024;
        public const int HalfCircle = 512;
        public const int QuarterCircle = 256;
        public const int AngleMask = 1023;

        // 0° ~ 90° (0..256) Sin(angle) * 1024 정수 LUT (사전 계산된 상수 — 부동소수점 런타임 의존 없음)
        private static readonly short[] QuarterSinLut = new short[QuarterCircle + 1]
        {
               0,    6,   13,   19,   25,   31,   38,   44,   50,   57,   63,   69,   75,   82,   88,   94,
             100,  107,  113,  119,  125,  132,  138,  144,  150,  156,  163,  169,  175,  181,  187,  194,
             200,  206,  212,  218,  224,  230,  237,  243,  249,  255,  261,  267,  273,  279,  285,  291,
             297,  303,  309,  315,  321,  327,  333,  339,  345,  351,  357,  363,  369,  374,  380,  386,
             392,  398,  403,  409,  415,  421,  426,  432,  438,  443,  449,  455,  460,  466,  472,  477,
             483,  488,  494,  499,  505,  510,  516,  521,  526,  532,  537,  543,  548,  553,  558,  564,
             569,  574,  579,  584,  590,  595,  600,  605,  610,  615,  620,  625,  630,  635,  640,  645,
             650,  654,  659,  664,  669,  674,  678,  683,  688,  692,  697,  702,  706,  711,  715,  720,
             724,  729,  733,  737,  742,  746,  750,  755,  759,  763,  767,  771,  775,  779,  784,  788,
             792,  796,  799,  803,  807,  811,  815,  819,  822,  826,  830,  834,  837,  841,  844,  848,
             851,  855,  858,  862,  865,  868,  872,  875,  878,  882,  885,  888,  891,  894,  897,  900,
             903,  906,  909,  912,  915,  917,  920,  923,  926,  928,  931,  934,  936,  939,  941,  944,
             946,  948,  951,  953,  955,  958,  960,  962,  964,  966,  968,  970,  972,  974,  976,  978,
             980,  982,  983,  985,  987,  989,  990,  992,  993,  995,  996,  998,  999, 1000, 1002, 1003,
            1004, 1006, 1007, 1008, 1009, 1010, 1011, 1012, 1013, 1014, 1015, 1016, 1016, 1017, 1018, 1018,
            1019, 1020, 1020, 1021, 1021, 1022, 1022, 1022, 1023, 1023, 1023, 1024, 1024, 1024, 1024, 1024,
            1024
        };

        /// <summary>64비트 정수 제곱근(floor(sqrt(n))). 음수는 0 반환.</summary>
        public static long ISqrt(long n)
        {
            if (n <= 0) return 0;
            ulong x = (ulong)n;
            ulong res = 0;
            ulong bit = 1UL << 62;
            while (bit > x) bit >>= 2;
            while (bit != 0)
            {
                if (x >= res + bit)
                {
                    x -= res + bit;
                    res = (res >> 1) + bit;
                }
                else
                {
                    res >>= 1;
                }
                bit >>= 2;
            }
            return (long)res;
        }

        /// <summary>32비트 정수 제곱근(floor(sqrt(n))). 음수는 0 반환.</summary>
        public static int ISqrt(int n) => n <= 0 ? 0 : (int)ISqrt((long)n);

        /// <summary>2D 정수 벡터 길이 floor(sqrt(dx^2 + dy^2)). 오버플로 방지(long 연산).</summary>
        public static long Length(long dx, long dy) => ISqrt(dx * dx + dy * dy);

        /// <summary>
        /// 결정론적 Sin 값 반환 (범위 -1024 .. +1024, 각도 0..1023 = 0°..360°).
        /// </summary>
        public static int Sin(int angle)
        {
            int a = angle & AngleMask;
            if (a <= QuarterCircle) return QuarterSinLut[a];
            if (a <= HalfCircle) return QuarterSinLut[HalfCircle - a];
            if (a <= HalfCircle + QuarterCircle) return -QuarterSinLut[a - HalfCircle];
            return -QuarterSinLut[FullCircle - a];
        }

        /// <summary>
        /// 결정론적 Cos 값 반환 (범위 -1024 .. +1024, 각도 0..1023 = 0°..360°).
        /// </summary>
        public static int Cos(int angle) => Sin(angle + QuarterCircle);

        /// <summary>
        /// 결정론적 정수 Atan2(dy, dx). 반환값 0..1023 (0 = +X, 256 = +Y, 512 = -X, 768 = -Y).
        /// (0, 0)은 0 반환.
        /// </summary>
        public static int Atan2(long dy, long dx)
        {
            if (dx == 0 && dy == 0) return 0;
            if (dx == 0) return dy > 0 ? QuarterCircle : (HalfCircle + QuarterCircle);
            if (dy == 0) return dx > 0 ? 0 : HalfCircle;

            long ax = dx < 0 ? -dx : dx;
            long ay = dy < 0 ? -dy : dy;

            // 1사분면 [0..256] 각도를 이진 탐색으로 LUT와 대조 (완전 결정론, 부동소수점 0)
            // tan(a) = sin(a)/cos(a) <= ay/ax  <=>  sin(a)*ax <= cos(a)*ay
            int lo = 0, hi = QuarterCircle;
            while (lo < hi)
            {
                int mid = (lo + hi + 1) >> 1;
                long sinM = QuarterSinLut[mid];
                long cosM = QuarterSinLut[QuarterCircle - mid];
                if (sinM * ax <= cosM * ay) lo = mid;
                else hi = mid - 1;
            }

            if (dx > 0 && dy > 0) return lo;
            if (dx < 0 && dy > 0) return HalfCircle - lo;
            if (dx < 0 && dy < 0) return HalfCircle + lo;
            return (FullCircle - lo) & AngleMask;
        }

        /// <summary>2D 벡터를 길이 <paramref name="scale"/>로 정규화합니다. 영벡터면 (0, 0).</summary>
        public static void Normalize(long dx, long dy, int scale, out int nx, out int ny)
        {
            long len = Length(dx, dy);
            if (len <= 0)
            {
                nx = 0;
                ny = 0;
                return;
            }
            nx = (int)((dx * scale) / len);
            ny = (int)((dy * scale) / len);
        }

        /// <summary>2D 벡터 (x, y)를 <paramref name="angle"/>(0..1023)만큼 반시계 회전합니다.</summary>
        public static void Rotate(long x, long y, int angle, out long rx, out long ry)
        {
            long c = Cos(angle);
            long s = Sin(angle);
            rx = (x * c - y * s) >> ScaleShift;
            ry = (x * s + y * c) >> ScaleShift;
        }

        /// <summary>두 각도(0..1023)의 최단 부호 있는 차이(-512..+511).</summary>
        public static int ShortestAngleDelta(int fromAngle, int toAngle)
        {
            int diff = (toAngle - fromAngle) & AngleMask;
            if (diff >= HalfCircle) diff -= FullCircle;
            return diff;
        }
    }
}
