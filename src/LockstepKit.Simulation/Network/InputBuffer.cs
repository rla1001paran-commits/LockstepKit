using System.Collections.Generic;

namespace LockstepKit.Simulation.Network
{
    /// <summary>
    /// 틱별 입력 버퍼
    /// 각 틱에 대한 모든 플레이어의 입력을 저장
    /// </summary>
    public class InputBuffer
    {
        /// <summary>
        /// 틱 → (플레이어ID → 커맨드 데이터)
        /// </summary>
        private Dictionary<int, Dictionary<int, byte[]>> _buffer
            = new Dictionary<int, Dictionary<int, byte[]>>();

        // GC 최적화: ClearUpToTick에서 매 틱 재사용
        private readonly List<int> _ticksToRemoveCache = new List<int>();

        // [GC Fix] GetMissingPlayers에서 매 프레임 new List 제거
        private readonly List<int> _missingPlayersCache = new List<int>();

        /// <summary>
        /// 입력 드라이버 ID 목록 — <b>누가</b> 입력을 보내야 하는가.
        ///
        /// <para>🔴 개수가 아니라 <b>ID</b> 를 들고 있는 것이 핵심이다 (2026-09-12 수정).
        /// 예전에는 <c>PlayerCount</c> 하나로 판정해서 <b>드라이버가 아닌 참가자가 보낸 입력이
        /// 정족수를 채워버렸다</b> — 관전자가 자기 입력을 넣으면 그 개수만으로 틱이 "준비됨" 이 되어,
        /// 정작 기다려야 할 드라이버의 입력을 건너뛰고 실행됐다.</para>
        ///
        /// <para>실측 증상: 전원 관전 + AI 구성에서 드라이버가 호스트 1명뿐인데,
        /// 클라이언트가 <b>자기 빈 입력</b>으로 정족수를 채우고 호스트의 환경 커맨드를 기다리지 않아
        /// <b>호스트만 밤이 되고 클라는 낮에 머물러 desync</b> 가 났다.</para>
        /// </summary>
        private readonly List<int> _driverIds = new List<int>(8);

        /// <summary>드라이버 수(읽기 전용). 표시·로그용 — 정족수 판정은 개수가 아니라 위 ID 목록으로 한다.</summary>
        public int PlayerCount => _driverIds.Count;

        /// <summary>드라이버가 아닌 입력도 받는다 — 리플레이 재생 전용 (녹화 파일에는 원본이 실행한 입력만 있다).</summary>
        public bool AcceptNonDriverInputs { get; set; }

        /// <summary>드라이버 목록을 통째로 교체한다 (이탈 처리 등).</summary>
        public void SetDrivers(List<int> driverIds)
        {
            _driverIds.Clear();
            if (driverIds == null) return;
            for (int i = 0; i < driverIds.Count; i++) _driverIds.Add(driverIds[i]);
        }

        /// <summary>
        /// 버퍼에 저장된 가장 오래된 틱
        /// </summary>
        public int OldestTick { get; private set; } = int.MaxValue;

        /// <summary>
        /// 버퍼에 저장된 가장 최신 틱
        /// </summary>
        public int NewestTick { get; private set; } = -1;

        public InputBuffer(List<int> driverIds)
        {
            SetDrivers(driverIds);
        }

        /// <summary>
        /// 입력 추가
        /// </summary>
        public void AddInput(int tick, int playerId, byte[] commandData)
        {
            // [Desync Fix 2026-10-28] 드라이버가 아닌 입력은 버린다.
            //   틱 게이트(HasAllInputsForTick)는 드라이버만 기다리는데 실행은 버퍼의 모든 입력을 한다 →
            //   드라이버가 아닌 입력은 "그 틱 실행 전에 도착했는지" 로 실행 여부가 클라마다 갈렸다.
            //   리플레이는 원본이 실행한 그대로 재현해야 하므로 예외 (AcceptNonDriverInputs).
            if (!AcceptNonDriverInputs && !_driverIds.Contains(playerId))
                return;

            if (!_buffer.ContainsKey(tick))
            {
                _buffer[tick] = new Dictionary<int, byte[]>(8); // [GC Fix] 최대 8명 플레이어 pre-size
            }

            _buffer[tick][playerId] = commandData;

            // 범위 업데이트
            if (tick < OldestTick) OldestTick = tick;
            if (tick > NewestTick) NewestTick = tick;
        }

        /// <summary>
        /// 특정 틱의 모든 입력이 도착했는지 확인
        /// </summary>
        public bool HasAllInputsForTick(int tick)
        {
            if (_driverIds.Count == 0) return true;   // 드라이버가 없으면 기다릴 대상도 없다

            if (!_buffer.TryGetValue(tick, out var tickInputs))
                return false;

            // 🔑 개수가 아니라 <b>지정된 드라이버가 전부 왔는지</b>를 본다.
            //    개수로 세면 드라이버가 아닌 참가자의 입력이 정족수를 채워 버린다.
            for (int i = 0; i < _driverIds.Count; i++)
            {
                if (!tickInputs.ContainsKey(_driverIds[i])) return false;
            }
            return true;
        }

        /// <summary>
        /// 특정 틱의 입력 가져오기
        /// </summary>
        public Dictionary<int, byte[]> GetInputsForTick(int tick)
        {
            if (_buffer.TryGetValue(tick, out var inputs))
                return inputs;

            return null;
        }

        /// <summary>
        /// 특정 틱까지의 입력 정리 (메모리 관리)
        /// </summary>
        public void ClearUpToTick(int tick)
        {
            _ticksToRemoveCache.Clear();

            foreach (var t in _buffer.Keys)
            {
                if (t <= tick)
                    _ticksToRemoveCache.Add(t);
            }

            for (int i = 0; i < _ticksToRemoveCache.Count; i++)
            {
                _buffer.Remove(_ticksToRemoveCache[i]);
            }

            // 범위 업데이트
            if (_ticksToRemoveCache.Count > 0)
            {
                OldestTick = tick + 1;
            }
        }

        /// <summary>
        /// 버퍼 초기화
        /// </summary>
        public void Clear()
        {
            _buffer.Clear();
            OldestTick = int.MaxValue;
            NewestTick = -1;
        }

        /// <summary>
        /// 특정 틱의 수신된 입력 수
        /// </summary>
        public int GetReceivedInputCount(int tick)
        {
            if (_buffer.TryGetValue(tick, out var tickInputs))
                return tickInputs.Count;

            return 0;
        }

        /// <summary>
        /// 아직 입력을 보내지 않은 플레이어 목록
        /// </summary>
        /// <remarks>
        /// [GC Fix] 반환 리스트는 내부 캐시 — 다음 호출 시 덮어씁니다.
        /// 호출자는 반환값을 장기 보관하지 마세요.
        /// </remarks>
        public List<int> GetMissingPlayers(int tick, List<int> allPlayerIds)
        {
            _missingPlayersCache.Clear();

            if (!_buffer.TryGetValue(tick, out var tickInputs))
            {
                // 모든 플레이어가 missing
                for (int i = 0; i < allPlayerIds.Count; i++)
                    _missingPlayersCache.Add(allPlayerIds[i]);
                return _missingPlayersCache;
            }

            for (int i = 0; i < allPlayerIds.Count; i++)
            {
                if (!tickInputs.ContainsKey(allPlayerIds[i]))
                    _missingPlayersCache.Add(allPlayerIds[i]);
            }

            return _missingPlayersCache;
        }
    }
}
