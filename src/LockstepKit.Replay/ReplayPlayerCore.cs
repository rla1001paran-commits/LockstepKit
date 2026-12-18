using System;
using System.Collections.Generic;

namespace LockstepKit.Replay
{
    /// <summary>
    /// 리플레이 재생 코어 (Pure C# — UnityEngine 의존 없음).
    ///
    /// 하는 일: 파일의 틱 스트림을 <b>틱 번호로 즉시 찾을 수 있게</b> 색인하고,
    /// 요청한 틱의 입력을 락스텝이 기대하는 형태로 돌려준다. 시뮬레이션은 건드리지 않는다.
    ///
    /// ★ 이 클래스의 존재 이유 절반은 <see cref="GetHumanInputsForTick"/> 의 <b>빈 틱 합성</b>이다.
    ///   그게 없으면 재생이 그냥 멈춘다 (아래 주석 참조).
    /// </summary>
    public class ReplayPlayerCore
    {
        #region 상태

        private ReplayData _data;

        // 틱 → 입력. 배열 선형 탐색을 피하기 위한 색인 (재생은 매 틱 조회한다).
        private readonly Dictionary<int, ReplayPlayerInput[]> _humanIndex
            = new Dictionary<int, ReplayPlayerInput[]>();
        private readonly Dictionary<int, ReplayPlayerInput[]> _aiIndex
            = new Dictionary<int, ReplayPlayerInput[]>();
        private readonly Dictionary<int, uint> _hashIndex = new Dictionary<int, uint>();
        private readonly Dictionary<int, ReplayProbe> _probeIndex = new Dictionary<int, ReplayProbe>();

        /// <summary>입력 드라이버 목록 (파일 값 → 없으면 명부에서 폴백).</summary>
        private int[] _driverIds = Array.Empty<int>();

        // [GC] 매 틱 호출되는 경로 — 반환 컬렉션을 재사용한다.
        private readonly Dictionary<int, byte[]> _tickInputsCache = new Dictionary<int, byte[]>(8);
        private static readonly ReplayPlayerInput[] _emptyInputs = Array.Empty<ReplayPlayerInput>();
        private static readonly byte[] _emptyBytes = Array.Empty<byte>();

        #endregion

        #region 조회

        public bool IsLoaded => _data != null;
        public ReplayData Data => _data;

        /// <summary>입력 드라이버 playerId 목록. <c>StartLockstep</c> 에 이 목록을 넘겨야 한다.</summary>
        public IReadOnlyList<int> DriverIds => _driverIds;

        public int StartTick => _data?.Start.StartTick ?? 0;
        public int FinalTick => _data?.FinalTick ?? 0;
        public int TotalTicks => Math.Max(0, FinalTick - StartTick);
        public int HashCount => _hashIndex.Count;

        /// <summary>
        /// 파일이 가진 <b>실제</b> 체크포인트 간격 (체크포인트가 1개 이하면 1).
        ///
        /// <para><b>왜 필요한가</b>: 재생 측 해시 간격을 이 값에 맞춰야 한다.
        /// 파일보다 촘촘히 돌면 <b>비용만 늘고 정밀도는 파일이 상한</b>이며(19/20 은 비교 없이 버려짐),
        /// 파일보다 드물게 돌면 진단 파일(1틱 간격)의 정밀도를 잃는다.</para>
        ///
        /// 최소 간격을 쓰는 이유 — 녹화 한 판의 간격은 균일하다
        /// (<c>RequestFinerHashCadence</c> 는 녹화 시작 시 1회뿐). 혹시 불균일하면
        /// <b>가장 촘촘한 쪽</b>을 따라가야 검증을 잃지 않는다.
        /// </summary>
        public int HashCheckpointInterval { get; private set; } = 1;
        public int HumanTickCount => _humanIndex.Count;
        public int AITickCount => _aiIndex.Count;

        #endregion

        #region 로드

        /// <summary>
        /// 리플레이를 색인해 재생 준비를 마친다.
        /// </summary>
        /// <returns>드라이버 목록을 확정했으면 true. false 면 재생을 시작해선 안 된다.</returns>
        public bool Load(ReplayData data)
        {
            Unload();

            if (data == null) return false;
            _data = data;

            IndexStream(data.HumanInputs, _humanIndex);
            IndexStream(data.AIInputs, _aiIndex);

            if (data.Hashes != null)
            {
                // 파일은 틱 오름차순으로 기록된다(RecordHash 호출 순서) → 인접 차이의 최소값이 간격이다.
                int minGap = int.MaxValue;
                int prevTick = int.MinValue;

                for (int i = 0; i < data.Hashes.Length; i++)
                {
                    var h = data.Hashes[i];
                    _hashIndex[h.Tick] = h.StateHash;   // 중복 틱은 마지막 값 (정상 파일엔 없음)
                    if (h.Probe != null) _probeIndex[h.Tick] = h.Probe;

                    if (prevTick != int.MinValue)
                    {
                        int gap = h.Tick - prevTick;
                        if (gap > 0 && gap < minGap) minGap = gap;
                    }
                    prevTick = h.Tick;
                }

                HashCheckpointInterval = (minGap == int.MaxValue) ? 1 : minGap;
            }

            _driverIds = ResolveDriverIds(data);
            return _driverIds.Length > 0;
        }

        public void Unload()
        {
            _data = null;
            _humanIndex.Clear();
            _aiIndex.Clear();
            _hashIndex.Clear();
            HashCheckpointInterval = 1;
            _probeIndex.Clear();
            _tickInputsCache.Clear();
            _driverIds = Array.Empty<int>();
        }

        private static void IndexStream(ReplayTickData[] stream,
                                        Dictionary<int, ReplayPlayerInput[]> index)
        {
            if (stream == null) return;
            for (int i = 0; i < stream.Length; i++)
            {
                var t = stream[i];
                if (t?.Inputs == null || t.Inputs.Length == 0) continue;
                index[t.Tick] = t.Inputs;
            }
        }

        /// <summary>
        /// 입력 드라이버 집합 확정.
        ///
        /// 1순위: 파일에 기록된 값 (<see cref="ReplayData.InputDriverPlayerIds"/>) — 확정값.
        /// 2순위: 명부에서 <b>AI 를 뺀</b> 목록 — 구버전 파일 폴백.
        ///        ⚠️ 전원 AI 판(= AI 대전 관전)은 이 폴백으로 복원되지 않는다.
        ///           원본에서는 <c>GetActivePlayerIds()</c> 가 호스트 1명으로 폴백했고
        ///           명부에는 누가 호스트였는지가 없기 때문이다 → 빈 배열 반환 = 재생 거부.
        /// </summary>
        private static int[] ResolveDriverIds(ReplayData data)
        {
            if (data.InputDriverPlayerIds != null && data.InputDriverPlayerIds.Length > 0)
            {
                var copy = (int[])data.InputDriverPlayerIds.Clone();
                Array.Sort(copy);
                return copy;
            }

            var roster = data.Start.RosterPlayerIds;
            if (roster == null || roster.Length == 0) return Array.Empty<int>();

            var isAI = data.Start.RosterIsAI;
            var list = new List<int>(roster.Length);
            for (int i = 0; i < roster.Length; i++)
            {
                bool ai = isAI != null && i < isAI.Length && isAI[i] == 1;
                if (!ai) list.Add(roster[i]);
            }

            list.Sort();
            return list.ToArray();
        }

        #endregion

        #region 재생 — 사람 입력 (1단계)

        /// <summary>
        /// 틱 <paramref name="tick"/> 의 사람 입력. <b>드라이버 전원분을 항상 채워 반환한다.</b>
        ///
        /// ★ 왜 전원분을 채우는가 — 락스텝의 틱 진행 게이트가
        /// <c>InputBuffer.HasAllInputsForTick</c> = <c>tickInputs.Count &gt;= PlayerCount</c> 다.
        /// 실제 게임에서는 모든 드라이버가 <b>매 틱</b> 입력을 제출하므로(빈 배열이라도) 항상 통과한다.
        /// 그런데 파일에는 <b>빈 틱을 저장하지 않았다</b>(용량 때문). 있는 것만 주입하면
        /// 그 틱에서 항목 수가 부족해 <b>재생이 영구 정지</b>한다.
        ///
        /// 커맨드가 있는 플레이어는 파일 값을, 나머지는 빈 배열을 넣는다.
        /// 빈 배열은 커맨드 실행부에서 그냥 무시되므로 시뮬 영향이 없다 —
        /// 원본에서 그 플레이어가 실제로 제출했던 것과 동일하다.
        ///
        /// [GC] 반환 딕셔너리는 내부 캐시다. 호출자는 보관하지 말 것.
        /// </summary>
        public Dictionary<int, byte[]> GetHumanInputsForTick(int tick)
        {
            _tickInputsCache.Clear();

            // 1) 드라이버 전원을 빈 입력으로 채운다 (게이트 통과 보장)
            for (int i = 0; i < _driverIds.Length; i++)
            {
                _tickInputsCache[_driverIds[i]] = _emptyBytes;
            }

            // 2) 파일에 있는 커맨드로 덮어쓴다
            if (_humanIndex.TryGetValue(tick, out var recorded))
            {
                for (int i = 0; i < recorded.Length; i++)
                {
                    var pi = recorded[i];
                    // 드라이버가 아닌 id 가 들어 있어도 넣는다 — 원본이 그렇게 실행했으므로 재현해야 한다.
                    // (게이트는 '이상'이므로 항목이 늘어도 통과한다)
                    _tickInputsCache[pi.PlayerId] = pi.CommandData ?? _emptyBytes;
                }
            }

            return _tickInputsCache;
        }

        #endregion

        #region 재생 — AI 입력 (1.5단계)

        /// <summary>
        /// 틱 <paramref name="tick"/> 의 AI 커맨드. <b>녹화 순서 그대로</b> 반환한다 (정렬하지 않는다).
        ///
        /// 1단계와 달리 빈 항목 합성이 필요 없다 — 1.5단계는 개수 게이트가 없고,
        /// 녹화된 것만 순서대로 실행하면 원본과 동일하다.
        /// </summary>
        public ReplayPlayerInput[] GetAIInputsForTick(int tick)
        {
            return _aiIndex.TryGetValue(tick, out var arr) ? arr : _emptyInputs;
        }

        #endregion

        #region 검증 / 종료

        /// <summary>이 틱의 기대 해시. 체크포인트가 없는 틱이면 false.</summary>
        public bool TryGetExpectedHash(int tick, out uint hash)
        {
            return _hashIndex.TryGetValue(tick, out hash);
        }

        /// <summary>이 틱의 기대 진단 스칼라. 구버전 파일이면 null.</summary>
        public ReplayProbe GetExpectedProbe(int tick)
        {
            return _probeIndex.TryGetValue(tick, out var p) ? p : null;
        }

        /// <summary>파일에 진단 데이터가 하나라도 있는가 (구버전 파일 안내용).</summary>
        public bool HasProbeData => _probeIndex.Count > 0;

        /// <summary>재생 종료 판정. 마지막 기록 틱을 지났으면 true.</summary>
        public bool IsFinished(int currentTick)
        {
            return _data != null && currentTick >= _data.FinalTick;
        }

        #endregion
    }
}
