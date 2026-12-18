using LockstepKit.Core.Snapshot;

namespace LockstepKit.Simulation.Deterministic
{
    /// <summary>
    /// 시드 기반 결정론적 랜덤 생성기
    /// Xorshift 알고리즘 사용 - 빠르고 모든 플랫폼에서 동일한 결과 보장
    /// </summary>
    public class DeterministicRandom
    {
        private uint _state;
        private readonly uint _initialSeed;

        /// <summary>
        /// 현재 시드 상태
        /// </summary>
        public uint State => _state;

        /// <summary>
        /// 초기 시드 값
        /// </summary>
        public uint InitialSeed => _initialSeed;

        /// <summary>
        /// 시드로 랜덤 생성기 초기화
        /// </summary>
        /// <param name="seed">시드 값 (0이면 1로 대체)</param>
        public DeterministicRandom(uint seed)
        {
            // Xorshift는 0을 시드로 사용할 수 없음
            _initialSeed = seed == 0 ? 1 : seed;
            _state = _initialSeed;
        }

        /// <summary>
        /// 시드 리셋 (초기 시드로 복원)
        /// </summary>
        public void Reset()
        {
            _state = _initialSeed;
        }

        /// <summary>
        /// 특정 시드로 리셋
        /// </summary>
        public void Reset(uint seed)
        {
            _state = seed == 0 ? 1 : seed;
        }

        /// <summary>
        /// 다음 랜덤 uint 값 생성 (Xorshift32 알고리즘)
        /// </summary>
        private uint NextUInt()
        {
            _state ^= _state << 13;
            _state ^= _state >> 17;
            _state ^= _state << 5;
            return _state;
        }

        /// <summary>
        /// 0 ~ (max-1) 범위의 정수 반환
        /// </summary>
        public int Next(int max)
        {
            if (max <= 0) return 0;
            return (int)(NextUInt() % (uint)max);
        }

        /// <summary>
        /// min ~ (max-1) 범위의 정수 반환
        /// </summary>
        public int Range(int min, int max)
        {
            if (max <= min) return min;
            return min + (int)(NextUInt() % (uint)(max - min));
        }

        /// <summary>
        /// min ~ max 범위의 float 반환
        /// </summary>
        public float Range(float min, float max)
        {
            if (max <= min) return min;
            float normalized = NextUInt() / (float)uint.MaxValue;
            return min + normalized * (max - min);
        }

        /// <summary>
        /// 0.0f ~ 1.0f 범위의 float 반환
        /// </summary>
        public float Value()
        {
            return NextUInt() / (float)uint.MaxValue;
        }

        /// <summary>
        /// true 또는 false 반환 (50% 확률)
        /// </summary>
        public bool NextBool()
        {
            return (NextUInt() & 1) == 1;
        }

        /// <summary>
        /// 지정된 확률로 true 반환
        /// </summary>
        /// <param name="probability">0.0f ~ 1.0f 사이의 확률</param>
        public bool Chance(float probability)
        {
            return Value() < probability;
        }

        /// <summary>
        /// 지정된 퍼센트 확률로 true 반환
        /// </summary>
        /// <param name="percent">0 ~ 100 사이의 퍼센트</param>
        public bool ChancePercent(int percent)
        {
            return Range(0, 100) < percent;
        }

        /// <summary>
        /// -1, 0, 1 중 하나 반환
        /// </summary>
        public int NextSign()
        {
            return Range(-1, 2);
        }

        /// <summary>
        /// 배열에서 랜덤 요소 선택
        /// </summary>
        public T Choose<T>(T[] array)
        {
            if (array == null || array.Length == 0)
                return default;
            return array[Next(array.Length)];
        }

        /// <summary>
        /// 리스트에서 랜덤 요소 선택
        /// </summary>
        public T Choose<T>(System.Collections.Generic.List<T> list)
        {
            if (list == null || list.Count == 0)
                return default;
            return list[Next(list.Count)];
        }

        /// <summary>
        /// Fisher-Yates 셔플 (배열 섞기)
        /// </summary>
        public void Shuffle<T>(T[] array)
        {
            if (array == null) return;

            for (int i = array.Length - 1; i > 0; i--)
            {
                int j = Next(i + 1);
                (array[i], array[j]) = (array[j], array[i]);
            }
        }

        /// <summary>
        /// Fisher-Yates 셔플 (리스트 섞기)
        /// </summary>
        public void Shuffle<T>(System.Collections.Generic.List<T> list)
        {
            if (list == null) return;

            for (int i = list.Count - 1; i > 0; i--)
            {
                int j = Next(i + 1);
                (list[i], list[j]) = (list[j], list[i]);
            }
        }

        #region 리플레이 스냅샷 (H3-REPLAY)

        /// <summary>[리플레이 스냅샷] 읽기만 한다. 새 필드는 여기 쓰거나 [SnapshotSkip("이유")] 를 붙인다 — 안 하면 에디터 누락 검사가 에러를 낸다 (H3-REPLAY).</summary>
        public void WriteSnapshot(SnapshotWriter w)
        {
            w.Begin(typeof(DeterministicRandom));
            w.Int(nameof(_state), (int)_state);
            w.Int(nameof(_initialSeed), (int)_initialSeed);
            w.End();
        }

        /// <summary>[리플레이 스냅샷 복원] WriteSnapshot 과 같은 순서로 읽는다 — 순서가 어긋나면 왕복 바이트 비교가 잡는다 (H3-REPLAY).</summary>
        public void ReadSnapshot(SnapshotReader r)
        {
            _state = (uint)r.Int();
            uint seed = (uint)r.Int(); if (seed != _initialSeed) throw new System.InvalidOperationException($"스냅샷 복원: 난수 초기 시드가 다르다 ({seed} / {_initialSeed}) — 다른 판의 스냅샷");
        }

        #endregion
    }
}
