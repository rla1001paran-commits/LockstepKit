using System;
using LockstepKit.Core;
using System.Collections.Generic;

namespace LockstepKit.Simulation.Deterministic
{
    /// <summary>
    /// 시뮬레이션용 결정론적 수학 유틸리티
    ///
    /// 모든 계산은 정수 기반으로 수행하여 부동소수점 오차를 방지합니다.
    /// 이 클래스의 메서드들은 모든 클라이언트에서 동일한 결과를 보장합니다.
    ///
    /// 사용 규칙:
    /// - 거리 비교: GridDistanceSquared 사용 (sqrt 사용 금지)
    /// - 범위 체크: IsInRangeSquared 사용
    /// - 정렬: DeterministicCompare 또는 NetworkId 비교자 사용 (DeterministicSort 는 11-21 삭제, H3-REFAC)
    /// </summary>
    public static class SimulationMath
    {
        #region 거리 계산 (정수 기반)

        /// <summary>
        /// 두 그리드 위치 사이의 거리 제곱 계산 (정수 기반, 결정론적)
        /// sqrt를 피하여 부동소수점 오차 방지
        /// </summary>
        public static int GridDistanceSquared(Int2 a, Int2 b)
        {
            int dx = a.X - b.X;
            int dy = a.Y - b.Y;
            return dx * dx + dy * dy;
        }

        /// <summary>
        /// 두 그리드 위치 사이의 맨해튼 거리 계산 (정수 기반, 결정론적)
        /// </summary>
        public static int ManhattanDistance(Int2 a, Int2 b)
        {
            // H3-REFAC: Math.Abs(int) → System.Math.Abs(int) (Mathf 가 그대로 위임, 결과 동일)
            return System.Math.Abs(a.X - b.X) + System.Math.Abs(a.Y - b.Y);
        }

        /// <summary>
        /// 정수 기반 체비셰프 거리 (8방향 이동 시 최소 이동 횟수)
        /// </summary>
        public static int ChebyshevDistance(Int2 a, Int2 b)
        {
            // H3-REFAC: 정수 오버로드 → System.Math (결과 동일)
            return System.Math.Max(System.Math.Abs(a.X - b.X), System.Math.Abs(a.Y - b.Y));
        }

        #endregion

        #region 범위 체크 (정수 기반)

        /// <summary>
        /// 그리드 위치가 지정된 범위 내에 있는지 확인 (정수 제곱 비교)
        /// </summary>
        /// <param name="a">첫 번째 그리드 위치</param>
        /// <param name="b">두 번째 그리드 위치</param>
        /// <param name="rangeSquared">범위의 제곱 (정수)</param>
        public static bool IsInRangeSquared(Int2 a, Int2 b, int rangeSquared)
        {
            return GridDistanceSquared(a, b) <= rangeSquared;
        }

        /// <summary>
        /// float 범위를 정수 범위 제곱으로 변환 (사전 계산용)
        /// </summary>
        public static int ToRangeSquared(float range)
        {
            return (int)Math.Round(range * range, MidpointRounding.AwayFromZero);
        }

        /// <summary>
        /// 그리드 위치가 지정된 정수 범위(1/100 타일 단위) 내에 있는지 확인.
        /// rangeX100 = (타일 범위) × 100. 결정론 완전 보장.
        /// 비교는 그리드(타일) 단위로 수행되므로 rangeX100 / 100 으로 환산.
        /// </summary>
        public static bool IsInRangeX100(Int2 a, Int2 b, int rangeX100)
        {
            int distanceSquared = GridDistanceSquared(a, b);
            int rangeTiles = rangeX100 / 100;
            int rangeSquared = rangeTiles * rangeTiles;
            return distanceSquared <= rangeSquared;
        }

        /// <summary>
        /// 점에서 직사각형(건물) 영역까지의 가장 가까운 격자 좌표 반환 (정수 기반, 결정론적)
        /// rectMin/rectMax는 inclusive (예: 2×2 건물 → rectMin=(0,0), rectMax=(1,1))
        /// </summary>
        public static Int2 NearestPointOnRect(Int2 point, Int2 rectMin, Int2 rectMax)
        {
            return new Int2(
                Clamp(point.X, rectMin.X, rectMax.X),
                Clamp(point.Y, rectMin.Y, rectMax.Y)
            );
        }

        /// <summary>
        /// 점에서 직사각형 영역까지의 거리 제곱 (정수 기반, 결정론적)
        /// 점이 영역 내부에 있으면 0 반환
        /// </summary>
        public static int GridDistanceSquaredToRect(Int2 point, Int2 rectMin, Int2 rectMax)
        {
            int dx = Clamp(point.X, rectMin.X, rectMax.X) - point.X;
            int dy = Clamp(point.Y, rectMin.Y, rectMax.Y) - point.Y;
            return dx * dx + dy * dy;
        }

        /// <summary>
        /// 두 직사각형 사이의 최단 거리 제곱 (정수). <see cref="GridDistanceSquaredToRect"/> 의 일반형 —
        /// 한쪽이 1×1 이면 결과가 같다(점↔사각형과 규칙 일치: 맞닿은 사각형은 거리 1, 겹치면 0).
        ///
        /// 건물 ↔ 건물 사거리 판정용. 좌상단 좌표끼리 재면 큰 건물의 가까운 변을 무시해
        /// 방향에 따라 사거리가 달라진다(2026-08-07 타워 사거리 비대칭과 같은 함정).
        /// </summary>
        public static int GridDistanceSquaredRectToRect(
            Int2 aMin, Int2 aMax, Int2 bMin, Int2 bMax)
        {
            int dx = AxisGap(aMin.X, aMax.X, bMin.X, bMax.X);
            int dy = AxisGap(aMin.Y, aMax.Y, bMin.Y, bMax.Y);
            return dx * dx + dy * dy;
        }

        /// <summary>한 축에서 두 구간 사이의 빈 칸 수. 겹치면 0.</summary>
        private static int AxisGap(int aMin, int aMax, int bMin, int bMax)
        {
            if (bMin > aMax) return bMin - aMax;
            if (aMin > bMax) return aMin - bMax;
            return 0;
        }

        /// <summary>
        /// 점이 직사각형 영역 기준 정수 범위(1/100 타일 단위) 내에 있는지 확인.
        /// rangeX100 = (타일 범위) × 100. 멀티타일 건물 사거리 판정용.
        /// </summary>
        public static bool IsInRangeOfRectX100(Int2 point, Int2 rectMin, Int2 rectMax, int rangeX100)
        {
            int distanceSquared = GridDistanceSquaredToRect(point, rectMin, rectMax);
            int rangeTiles = rangeX100 / 100;
            int rangeSquared = rangeTiles * rangeTiles;
            return distanceSquared <= rangeSquared;
        }

        #endregion

        #region 결정론적 비교 및 선택

        /// <summary>
        /// 두 위치 중 기준 위치에 더 가까운 위치 반환 (결정론적)
        /// 거리가 같을 경우 좌표 기반으로 결정론적 선택
        /// </summary>
        public static Int2 GetCloser(Int2 reference, Int2 a, Int2 b)
        {
            int distA = GridDistanceSquared(reference, a);
            int distB = GridDistanceSquared(reference, b);

            if (distA < distB) return a;
            if (distB < distA) return b;

            // 거리가 같으면 좌표 기반 결정론적 선택 (X 우선, 그다음 Y)
            if (a.X != b.X) return a.X < b.X ? a : b;
            return a.Y < b.Y ? a : b;
        }

        /// <summary>
        /// 그리드 위치 결정론적 비교 (정렬용)
        /// 거리제곱 → X → Y 순으로 비교
        /// </summary>
        public static int CompareByDistance(Int2 reference, Int2 a, Int2 b)
        {
            int distA = GridDistanceSquared(reference, a);
            int distB = GridDistanceSquared(reference, b);

            int distCompare = distA.CompareTo(distB);
            if (distCompare != 0) return distCompare;

            int xCompare = a.X.CompareTo(b.X);
            if (xCompare != 0) return xCompare;

            return a.Y.CompareTo(b.Y);
        }

        /// <summary>
        /// (타일, 거리제곱) 튜플 결정론적 비교 (정렬용)
        /// </summary>
        public static int CompareTileDistance((Int2 tile, int distanceSquared) a, (Int2 tile, int distanceSquared) b)
        {
            int distCompare = a.distanceSquared.CompareTo(b.distanceSquared);
            if (distCompare != 0) return distCompare;

            int xCompare = a.tile.X.CompareTo(b.tile.X);
            if (xCompare != 0) return xCompare;

            return a.tile.Y.CompareTo(b.tile.Y);
        }

        #endregion

        #region 정수 기반 제곱근 및 정규화

        /// <summary>
        /// 정수 제곱근 (Newton-Raphson 알고리즘)
        /// 결정론적 sqrt 대체 - 모든 클라이언트에서 동일한 결과 보장
        /// </summary>
        public static long IntSqrt(long n)
        {
            if (n <= 0) return 0;
            if (n == 1) return 1;

            long x = n;
            long y = (x + 1) / 2;

            while (y < x)
            {
                x = y;
                y = (x + n / x) / 2;
            }

            return x;
        }

        /// <summary>
        /// 정수 atan2 — 방향 (dx, dz) 의 각도를 밀리도(0 ~ 359999)로. 0 = +Z, 90000 = +X
        /// (<c>Mathf.Atan2(dx, dz) * Rad2Deg</c> 와 같은 기준).
        ///
        /// float atan2 는 PC·빌드(Mono/IL2CPP)마다 최하위 비트가 갈릴 수 있다. 방향이 8종뿐일 때는 드러나지 않았지만
        /// 직선 궤적은 각도를 임의 값으로 만들고 회전은 desync 해시에 들어간다 → 표 조회로 대체 (2026-10-04).
        /// 표 = atan(i/256) 의 밀리도(오프라인 계산 후 리터럴로 고정), 사이는 선형 보간. 오차 ≤ 1 밀리도.
        /// </summary>
        public static int Atan2MilliDegrees(int dx, int dz)
        {
            if (dx == 0 && dz == 0) return 0;
            long ax = dx < 0 ? -(long)dx : dx;
            long az = dz < 0 ? -(long)dz : dz;

            // 1사분면 각도 (+Z 에서 +X 쪽으로)
            int a = ax <= az ? AtanRatioMilli(ax, az) : 90000 - AtanRatioMilli(az, ax);

            int r;
            if (dx >= 0) r = dz >= 0 ? a : 180000 - a;
            else         r = dz < 0 ? 180000 + a : 360000 - a;
            return r >= 360000 ? r - 360000 : r;
        }

        /// <summary>
        /// 정수 sin/cos — 각도(밀리도, <see cref="Atan2MilliDegrees"/> 와 같은 기준: 0 = +Z, 90000 = +X) 의
        /// 단위 방향 벡터를 ×65536 고정소수점으로. <c>dx = sin</c>, <c>dz = cos</c>.
        /// 표 = sin(0°~90°, 1° 간격) ×65536 (오프라인 계산 후 리터럴로 고정), 사이는 선형 보간. 오차 ≤ 3/65536.
        /// [R-2-6] 비행체 회전 반경 이동(진행 방향으로 전진)에 쓴다 — float sin/cos 는 PC·빌드마다 갈릴 수 있다.
        /// </summary>
        public static void SinCosMilliDegrees(int milliDegrees, out int sin65536, out int cos65536)
        {
            int a = milliDegrees % 360000;
            if (a < 0) a += 360000;
            int quadrant = a / 90000;
            int r = a - quadrant * 90000;            // 0 ~ 89999
            int s = SinQuarterMilli(r);
            int c = SinQuarterMilli(90000 - r);
            switch (quadrant)
            {
                case 0: sin65536 = s; cos65536 = c; break;
                case 1: sin65536 = c; cos65536 = -s; break;
                case 2: sin65536 = -s; cos65536 = -c; break;
                default: sin65536 = -c; cos65536 = s; break;
            }
        }

        /// <summary>sin(밀리도) ×65536, 0 ≤ milli ≤ 90000.</summary>
        private static int SinQuarterMilli(int milli)
        {
            int i = milli / 1000;
            if (i >= 90) return SIN_TABLE_65536[90];
            int f = milli - i * 1000;                 // 0 ~ 999
            int lo = SIN_TABLE_65536[i];
            return lo + (SIN_TABLE_65536[i + 1] - lo) * f / 1000;
        }

        private static readonly int[] SIN_TABLE_65536 =
        {
            0, 1144, 2287, 3430, 4572, 5712, 6850, 7987, 9121, 10252, 11380, 12505, 13626,
            14742, 15855, 16962, 18064, 19161, 20252, 21336, 22415, 23486, 24550, 25607, 26656, 27697,
            28729, 29753, 30767, 31772, 32768, 33754, 34729, 35693, 36647, 37590, 38521, 39441, 40348,
            41243, 42126, 42995, 43852, 44695, 45525, 46341, 47143, 47930, 48703, 49461, 50203, 50931,
            51643, 52339, 53020, 53684, 54332, 54963, 55578, 56175, 56756, 57319, 57865, 58393, 58903,
            59396, 59870, 60326, 60764, 61183, 61584, 61966, 62328, 62672, 62997, 63303, 63589, 63856,
            64104, 64332, 64540, 64729, 64898, 65048, 65177, 65287, 65376, 65446, 65496, 65526, 65536,
        };

        /// <summary>atan(num/den) 밀리도, 0 ≤ num ≤ den, den &gt; 0.</summary>
        private static int AtanRatioMilli(long num, long den)
        {
            // 인덱스 고정소수점: 정수부 = 표 칸(0~256), 하위 16비트 = 칸 안 비율.
            //   num ≤ den 이고 좌표는 mm(맵 수십만 mm) 이하라 num·2^24 는 long 에 충분히 들어간다.
            long t = (num << 24) / den;
            int i = (int)(t >> 16);
            if (i >= 256) return ATAN_TABLE_MILLI[256];
            int f = (int)(t & 0xFFFF);
            int lo = ATAN_TABLE_MILLI[i];
            return lo + (int)(((long)(ATAN_TABLE_MILLI[i + 1] - lo) * f + 32768) >> 16);
        }

        private static readonly int[] ATAN_TABLE_MILLI =
        {
            0, 224, 448, 671, 895, 1119, 1343, 1566, 1790, 2013, 2237, 2460, 2684, 2907, 3130, 3353,
            3576, 3799, 4022, 4245, 4467, 4690, 4912, 5134, 5356, 5578, 5799, 6021, 6242, 6463, 6684, 6905,
            7125, 7345, 7565, 7785, 8005, 8224, 8443, 8662, 8881, 9099, 9317, 9535, 9752, 9970, 10187, 10403,
            10620, 10836, 11051, 11267, 11482, 11697, 11911, 12125, 12339, 12553, 12766, 12978, 13191, 13403, 13614, 13825,
            14036, 14247, 14457, 14666, 14876, 15085, 15293, 15501, 15709, 15916, 16123, 16329, 16535, 16740, 16945, 17150,
            17354, 17558, 17761, 17964, 18166, 18368, 18569, 18770, 18970, 19170, 19370, 19569, 19767, 19965, 20163, 20360,
            20556, 20752, 20947, 21142, 21337, 21531, 21724, 21917, 22109, 22301, 22493, 22683, 22874, 23063, 23253, 23441,
            23629, 23817, 24004, 24191, 24376, 24562, 24747, 24931, 25115, 25298, 25481, 25663, 25844, 26025, 26206, 26386,
            26565, 26744, 26922, 27100, 27277, 27453, 27629, 27805, 27979, 28154, 28327, 28501, 28673, 28845, 29017, 29187,
            29358, 29527, 29697, 29865, 30033, 30201, 30368, 30534, 30700, 30865, 31030, 31194, 31357, 31520, 31682, 31844,
            32005, 32166, 32326, 32486, 32645, 32803, 32961, 33118, 33275, 33431, 33587, 33742, 33896, 34050, 34203, 34356,
            34509, 34660, 34811, 34962, 35112, 35262, 35410, 35559, 35707, 35854, 36001, 36147, 36293, 36438, 36582, 36726,
            36870, 37013, 37155, 37297, 37439, 37579, 37720, 37859, 37999, 38137, 38276, 38413, 38550, 38687, 38823, 38959,
            39094, 39228, 39362, 39496, 39629, 39762, 39894, 40025, 40156, 40286, 40416, 40546, 40675, 40803, 40931, 41059,
            41186, 41312, 41438, 41564, 41689, 41814, 41938, 42061, 42184, 42307, 42429, 42551, 42672, 42793, 42913, 43033,
            43152, 43271, 43390, 43508, 43625, 43742, 43859, 43975, 44091, 44206, 44321, 44435, 44549, 44662, 44775, 44888,
            45000,
        };

        /// <summary>
        /// 정수 기반 ceil(sqrt(n)) — (int)Math.Ceiling(Mathf.Sqrt(n)) 결정론적 대체
        /// 모든 클라이언트에서 동일한 결과 보장
        /// </summary>
        public static int IntCeilSqrt(int n)
        {
            if (n <= 0) return 0;
            if (n == 1) return 1;
            long root = IntSqrt((long)n);
            if (root * root < n) root++;
            return (int)root;
        }

        #endregion

        #region 유틸리티

        /// <summary>
        /// 정수 기반 클램프
        /// </summary>
        public static int Clamp(int value, int min, int max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        /// <summary>
        /// 정수 기반 절대값
        /// </summary>
        public static int Abs(int value)
        {
            return value < 0 ? -value : value;
        }

        /// <summary>
        /// 정수 기반 부호 (-1, 0, 1)
        /// </summary>
        public static int Sign(int value)
        {
            if (value > 0) return 1;
            if (value < 0) return -1;
            return 0;
        }

        /// <summary>
        /// 정수 기반 최소값
        /// </summary>
        public static int Min(int a, int b)
        {
            return a < b ? a : b;
        }

        /// <summary>
        /// 정수 기반 최대값
        /// </summary>
        public static int Max(int a, int b)
        {
            return a > b ? a : b;
        }

        #endregion

        #region 데미지 보정 (정수 기반)

        /// <summary>
        /// 고저차 데미지 보정 (결정론적, 순수 정수 연산)
        /// 높이차 1.0당 ±10%, 최대 ±25%
        /// 예: 높이차 2.0 → +20%, 높이차 -1.5 → -15%
        /// </summary>
        /// <param name="baseDamage">기본 데미지 (정수)</param>
        /// <param name="attackerHeight">공격자 타일 높이</param>
        /// <param name="defenderHeight">방어자 타일 높이</param>
        /// <returns>보정된 데미지 (최소 1)</returns>
        public static int ApplyHeightDamageModifier(int baseDamage, float attackerHeight, float defenderHeight)
        {
            // 높이를 cm 단위 정수로 변환 (부동소수점 비교 회피)
            int attackerCm = HeightToCm(attackerHeight);
            int defenderCm = HeightToCm(defenderHeight);
            int heightDiffCm = attackerCm - defenderCm;

            // 높이차 → 퍼센트 보정 (cm/10 = 높이 1.0당 10%)
            // ±25% 제한
            int modifierPct = Clamp(heightDiffCm / 10, -25, 25);

            // 동일 높이면 보정 없이 즉시 반환
            if (modifierPct == 0)
                return baseDamage;

            // 순수 정수 연산: baseDamage * (100 + pct) / 100
            int result = baseDamage * (100 + modifierPct) / 100;
            return result > 0 ? result : 1;
        }

        /// <summary>
        /// 타일 높이(float) → cm 정수. ⚠️ 결정론: <b>double 로 계산한다.</b>
        ///
        /// 예전 <c>(int)Math.Round(h * 100f, MidpointRounding.AwayFromZero)</c> 는 float 곱의 중간 정밀도가 런타임마다 다를 수 있어
        /// (에디터 Mono ↔ 빌드 IL2CPP) .5 경계에서 1cm 가 갈렸다 → 보정 1% → 피해 1.
        /// float→double 변환은 무손실이고 double 곱·반올림은 두 런타임에서 같은 결과다.
        /// 반올림 규칙은 기존과 같은 짝수 반올림(Mathf.RoundToInt = Math.Round 기본값).
        /// </summary>
        public static int HeightToCm(float height)
        {
            return (int)System.Math.Round((double)height * 100.0, System.MidpointRounding.ToEven);
        }

        /// <summary>
        /// 고저차 데미지 보정 (결정론적, 공격자 높이를 cm 정수로 사전 저장한 경우)
        /// Cannon AoE 등 지연 데미지에서 발사 시점의 높이를 보존하여 사용
        /// </summary>
        public static int ApplyHeightDamageModifierFromCm(int baseDamage, int attackerHeightCm, float defenderHeight)
        {
            int defenderCm = HeightToCm(defenderHeight);
            int heightDiffCm = attackerHeightCm - defenderCm;
            int modifierPct = Clamp(heightDiffCm / 10, -25, 25);

            if (modifierPct == 0)
                return baseDamage;

            int result = baseDamage * (100 + modifierPct) / 100;
            return result > 0 ? result : 1;
        }

        #endregion

        #region 데미지 공식 (B-1: 원작 퍼센트 감쇄 방식)

        /// <summary>방어력 퍼센트 상한. 100 이면 완전 무적이 되므로 클램프.</summary>
        public const int DEFENSE_MAX_PERCENT = 90;

        /// <summary>대상 유형 계수 '없음'(표기 공격력 그대로). B-3 에서 병종별 실제 계수로 대체 예정.</summary>
        public const int DAMAGE_COEFF_NONE = 100;

        /// <summary>
        /// 데미지 계산 — <b>원작(임진록2) 방식: 방어력은 퍼센트 감쇄</b>.
        ///
        ///   데미지 = 공격력 × (100 − 방어력%) / 100 × 대상유형계수% / 100
        ///
        /// 왜 뺄셈이 아닌가:
        ///   구 공식 `max(1, ATK − DEF)` 는 방어력이 공격력을 넘는 순간 절벽처럼 무력화된다
        ///   (창병 ATK12 vs DEF30 → 데미지 1). 그래서 원작 수치(유닛 DEF 30~40)를 쓸 수 없어
        ///   2026-07-23 에 조선 유닛 DEF 를 전부 0 으로 밀어야 했고, 결과적으로 '방어력'이라는
        ///   밸런스 축 자체가 사라졌다. 퍼센트 감쇄는 모든 공격자에게 비례 적용되므로
        ///   원작 수치를 그대로 쓸 수 있고 병종 상성(계수)을 얹을 자리가 생긴다.
        ///
        /// 결정론: 정수 곱셈을 모두 먼저 수행하고 마지막에 한 번만 나눈다(정밀도 손실 최소화).
        ///         long 누산으로 오버플로 없음. float 미사용.
        /// 하한: 구 공식과 동일하게 최소 1 (0 데미지로 교착되는 것 방지).
        /// </summary>
        /// <param name="attackPower">공격력(유효값 — 격려·연구·레벨 반영 후)</param>
        /// <param name="defensePercent">대상 방어력. <b>퍼센트 단위</b>. 0~DEFENSE_MAX_PERCENT 로 클램프</param>
        /// <param name="coeffPercent">대상 유형 계수(퍼센트). 100 = 표기 그대로, 300 = 3배</param>
        public static int ComputeDamage(int attackPower, int defensePercent, int coeffPercent)
        {
            if (attackPower <= 0)
                return 0;

            int def = Clamp(defensePercent, 0, DEFENSE_MAX_PERCENT);
            int coeff = coeffPercent > 0 ? coeffPercent : DAMAGE_COEFF_NONE;

            long damage = (long)attackPower * (100 - def) * coeff / 10000L;
            return damage < 1 ? 1 : (int)damage;
        }

        #endregion
    }
}
