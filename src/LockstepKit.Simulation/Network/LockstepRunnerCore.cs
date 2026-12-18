using System;
using System.Collections.Generic;
using LockstepKit.Core;

namespace LockstepKit.Simulation.Network
{
    /// <summary>
    /// Lockstep 게임 실행 코어 (Pure C# - MonoBehaviour 의존성 없음)
    ///
    /// 게임 실행 상태 관리 및 틱 처리 로직
    /// 외부 의존성은 콜백/인터페이스로 주입
    /// </summary>
    public class LockstepRunnerCore
    {

        /// <summary>
        /// 게임 실행 중 여부
        /// </summary>
        public bool IsGameRunning { get; private set; }

        /// <summary>
        /// 현재 틱의 입력 데이터
        /// </summary>
        private Dictionary<int, byte[]> _currentTickInputs;

        // 이벤트
        public event Action OnGameStarted;
        public event Action OnGameStopped;
        public event Action<int> OnTickProcessed;
        public event Action OnTimeout;

        // 콜백 (외부 의존성 주입)
        private Func<byte[]> _commandCollector;           // 커맨드 수집
        private Action<int, int, byte[]> _commandExecutor; // 커맨드 실행 (tick, playerId, data)
        private Action<int> _environmentProcessor;         // 환경 진행 (tick) - 커맨드 후, 통행 테이블 전 (Phase 1.1, H3-DSa)
        private Action<int> _navTableUpdater;             // 경로탐색 통행 테이블 dirty 반영 (tick) - 커맨드 후, AI 판단 전 (Phase 1.2)
        private Action<int> _aiTickProcessor;              // AI 판단+커맨드 실행 (tick) - 사람 커맨드 후, 경로 탐색 전 (Phase 1.5, 로컬·결정론)
        private Action<int> _pathfindingProcessor;         // 경로 탐색 큐 처리 (tick) - 커맨드 후, 유닛 업데이트 전
        private Action<int> _gameLogicUpdater;             // 게임 로직 업데이트 (tick)
        private Action _simulationAdvance;                  // 시뮬레이션 틱 진행
        private Action<int> _triggerProcessor;             // 맵 트리거 (tick) - 유닛 갱신 후, 해시 전 (M-14a)
        private Action<byte[]> _inputSubmitter;            // 입력 제출

        /// <summary>
        /// [리플레이 재생] 틱 입력을 파일에서 주입하는 훅. null 이면 평시(로컬 수집).
        ///
        /// 왜 <c>Action&lt;int&gt;</c> 인가 — 주입 대상이 <b>여러 플레이어</b>라서 기존
        /// <c>_commandCollector</c>(반환값 1개) / <c>_inputSubmitter</c>(로컬 1명) 로는 표현이 안 된다.
        /// 그렇다고 코어가 리플레이 데이터 타입을 알면 <c>Simulation → Network.Replay</c> 참조가 생긴다
        /// (그 방향은 이미 순환이라 늘리지 않는다). 그래서 <b>틱 번호만 넘기고 나머지는 전부
        /// 어댑터가 처리</b>하는 형태로 둔다 — 코어는 리플레이의 존재만 알고 내용은 모른다.
        /// </summary>
        private Action<int> _replayInputInjector;

        // GC 최적화: ApplyCommands에서 매 틱 재사용
        private readonly List<int> _sortedPlayerIdsCache = new List<int>();

        /// <summary>
        /// 생성자
        /// </summary>
        public LockstepRunnerCore()
        {
        }

        #region 의존성 주입

        /// <summary>
        /// 커맨드 수집기 설정
        /// </summary>
        public void SetCommandCollector(Func<byte[]> collector)
        {
            _commandCollector = collector;
        }

        /// <summary>
        /// 커맨드 실행기 설정
        /// </summary>
        public void SetCommandExecutor(Action<int, int, byte[]> executor)
        {
            _commandExecutor = executor;
        }

        /// <summary>
        /// 경로 탐색 큐 처리기 설정
        /// [Desync Fix] 커맨드 적용 후, 시뮬레이션 진행 전에 호출
        /// OnTick 구독 순서 문제를 해결하기 위해 명시적 호출 순서 보장
        /// </summary>
        public void SetPathfindingProcessor(Action<int> processor)
        {
            _pathfindingProcessor = processor;
        }

        /// <summary>
        /// 환경 진행 설정 (Phase 1.1, H3-DSa) — 낮/밤 · 날씨 · 침수 · 풍향을 <b>전 클라가 같은 판단으로</b> 바꾼다.
        ///
        /// 예전엔 호스트만 판단해 커맨드로 보냈다(서버가 sim 을 돌리지 않으면 환경이 멈춘다 → 데디 서버 선행 작업).
        /// 왜 1.2 앞인가 — 침수가 통행성을 바꾼다. 커맨드 시절에도 침수는 1단계(커맨드 적용)에서 들어갔으므로
        /// 같은 자리에 두면 통행 테이블 · AI · 경로탐색이 환경을 보는 순서가 그대로다.
        ///
        /// 미주입 시 no-op (환경 매니저 없는 테스트 씬).
        /// </summary>
        public void SetEnvironmentProcessor(Action<int> processor)
        {
            _environmentProcessor = processor;
        }

        /// <summary>
        /// 경로탐색 통행 테이블 갱신기 설정 (Phase 1.2)
        ///
        /// 왜 AI(1.5) 보다 앞인가 — 커맨드 적용(1단계)에서 건물이 세워지거나 파괴되면 통행성이 바뀐다.
        /// 갱신이 AI 뒤에 있으면 <b>AI 는 같은 틱에서 낡은 테이블</b>로 경로를 계획한다
        /// (건물이 막은 통로를 열린 것으로 보거나 그 반대). 결정론은 유지되지만 판단 품질이 떨어지고,
        /// 무엇보다 <b>첫 틱에는 테이블이 아예 없어</b> AI 이동만 레거시 경로로 새어나갔다.
        ///
        /// 미주입 시 no-op (타일맵 없는 테스트 씬).
        /// </summary>
        public void SetNavTableUpdater(Action<int> updater)
        {
            _navTableUpdater = updater;
        }

        /// <summary>
        /// AI 틱 처리기 설정 (Phase 1.5)
        /// 사람 커맨드 적용 후, 경로 탐색 전에 호출 — AI 판단 + AI 커맨드를 로컬·결정론으로 실행.
        /// 미주입 시 no-op (AI 없는 게임).
        /// </summary>
        public void SetAITickProcessor(Action<int> processor)
        {
            _aiTickProcessor = processor;
        }

        /// <summary>
        /// 게임 로직 업데이터 설정
        /// </summary>
        public void SetGameLogicUpdater(Action<int> updater)
        {
            _gameLogicUpdater = updater;
        }

        /// <summary>
        /// 시뮬레이션 틱 진행 콜백 설정
        /// </summary>
        public void SetSimulationAdvance(Action advance)
        {
            _simulationAdvance = advance;
        }

        /// <summary>
        /// 맵 트리거 단계 설정 (M-14a) — 틱의 마지막 시스템 단계. 트리거가 없는 맵에서는 즉시 끝난다.
        /// </summary>
        public void SetTriggerProcessor(Action<int> processor)
        {
            _triggerProcessor = processor;
        }

        /// <summary>
        /// 입력 제출 콜백 설정
        /// </summary>
        public void SetInputSubmitter(Action<byte[]> submitter)
        {
            _inputSubmitter = submitter;
        }

        /// <summary>
        /// [리플레이 재생] 입력 주입기 설정. null 을 넣으면 평시 동작(로컬 수집)으로 복귀한다.
        ///
        /// 설정 시 <see cref="HandleInputRequired"/> 가 로컬 커맨드를 수집하지 <b>않고</b>
        /// 이 훅만 호출한다 — 재생 중에는 시뮬 입력을 새로 만들지 않는다는 원칙의 구현 지점.
        ///
        /// ※ AI 스트림 재생은 별도 훅이 필요 없다. <see cref="SetAITickProcessor"/> 에
        ///   "판단하는 처리기" 대신 "녹화를 재생하는 처리기" 를 넣으면 된다 (같은 시그니처).
        /// </summary>
        public void SetReplayInputInjector(Action<int> injector)
        {
            _replayInputInjector = injector;
        }

        #endregion

        #region 게임 시작/종료

        /// <summary>
        /// 게임 시작
        /// </summary>
        public void StartGame()
        {
            IsGameRunning = true;
            _currentTickInputs = null;
            OnGameStarted?.Invoke();
        }

        /// <summary>
        /// 게임 정지
        /// </summary>
        public void StopGame()
        {
            IsGameRunning = false;
            _currentTickInputs = null;
            OnGameStopped?.Invoke();
        }

        /// <summary>
        /// 게임 재시작을 위한 상태 초기화
        /// </summary>
        public void ResetForNewGame()
        {
            IsGameRunning = false;
            _currentTickInputs = null;

            // [리플레이] 재생 훅 잔존 방지 — 재생 후 평시 게임을 시작하면 입력이 안 들어온다.
            //   (StartGameInternal 이 매번 명시적으로 설정하지만, 이중 안전망으로 둔다)
            _replayInputInjector = null;
        }

        #endregion

        #region 틱 처리 (LockstepManager 이벤트 핸들러용)

        /// <summary>
        /// 틱 입력 준비됨 핸들러
        /// </summary>
        public void HandleTickInputsReady(int tick, Dictionary<int, byte[]> inputs)
        {
            _currentTickInputs = inputs;
        }

        /// <summary>
        /// 틱 실행 핸들러
        ///
        /// [Desync Fix] 실행 순서 명시적 보장:
        /// 1. 커맨드 적용 (이동 명령 → PathfindingQueue에 추가)
        /// 1.1. 환경 진행 (낮/밤 · 날씨 · 침수 · 풍향 — 전 클라 같은 판단, H3-DSa)
        /// 1.2. 경로탐색 통행 테이블 dirty 반영 (커맨드가 바꾼 통행성을 AI·경로탐색이 같은 틱에 본다)
        /// 1.5. AI 판단 + AI 커맨드 실행
        /// 2. 경로 탐색 큐 처리 (경로 할당)
        /// 3. 시뮬레이션 틱 진행 (OnTick 이벤트 → 유닛 업데이트)
        /// </summary>
        public void HandleTickExecute(int tick)
        {
            // 1. 커맨드 적용 (이동 명령 → PathfindingQueue에 추가)
            if (_currentTickInputs != null)
            {
                ApplyCommands(tick, _currentTickInputs);
            }

            // 1.1 환경 진행 — 커맨드(치트·아레나 환경 변경 포함) 적용 뒤, 통행 테이블 갱신 전 (침수가 통행성을 바꾼다).
            _environmentProcessor?.Invoke(tick);

            // 1.2 경로탐색 통행 테이블 dirty 반영 — AI 판단·경로 탐색보다 반드시 먼저.
            //   여기가 결정론 고정 지점이다. 타일 쓰기 시점에는 dirty 만 찍고 재계산은 여기서만 한다
            //   (틱 중간에 테이블이 바뀌면 같은 틱 안의 경로 결과가 호출 순서에 따라 갈린다).
            _navTableUpdater?.Invoke(tick);

            // 1.5 AI 판단 + AI 커맨드 실행 (로컬·결정론, 네트워크 미경유)
            // 사람 커맨드 직후 / 경로 탐색 직전 → AI 이동 커맨드도 같은 틱 PathfindingQueue에 함께 처리
            _aiTickProcessor?.Invoke(tick);

            // 2. 경로 탐색 큐 처리 (시뮬레이션 진행 전에 경로 할당)
            // [Desync Fix] OnTick 구독 순서 문제 해결
            _pathfindingProcessor?.Invoke(tick);

            // 3. 게임 로직 업데이트 — LockstepRunner.UpdateGameLogic(자원 재생 · 건물 생산 등)이 SetGameLogicUpdater 로 연결된다
            _gameLogicUpdater?.Invoke(tick);

            // 4. 시뮬레이션 틱 진행 (OnTick 이벤트 발생 → 유닛 업데이트)
            _simulationAdvance?.Invoke();

            // 5. 맵 트리거 (M-14a) — 이 틱의 모든 시스템이 끝난 뒤, 해시 계산 전. 고정 위치다.
            //    트리거 동작이 바꾼 상태가 같은 틱의 해시에 들어간다.
            _triggerProcessor?.Invoke(tick);

            OnTickProcessed?.Invoke(tick);
        }

        /// <summary>
        /// 입력 요청 핸들러
        /// </summary>
        public void HandleInputRequired(int targetTick)
        {
            // [리플레이 재생] 파일에서 주입 — 로컬 수집은 하지 않는다.
            if (_replayInputInjector != null)
            {
                _replayInputInjector(targetTick);
                return;
            }

            CollectAndSubmitInput(targetTick);
        }

        /// <summary>
        /// 타임아웃 핸들러
        /// </summary>
        public void HandleTimeout()
        {
            OnTimeout?.Invoke();
        }

        #endregion

        #region 입력 수집

        /// <summary>
        /// 입력 수집 및 전송
        /// </summary>
        protected virtual void CollectAndSubmitInput(int targetTick)
        {
            byte[] commandData = _commandCollector?.Invoke() ?? Array.Empty<byte>();
            _inputSubmitter?.Invoke(commandData);
        }

        #endregion

        #region 커맨드 적용

        /// <summary>
        /// 커맨드 적용
        /// </summary>
        protected virtual void ApplyCommands(int tick, Dictionary<int, byte[]> inputs)
        {
            // 플레이어 순서대로 처리 (결정론 보장) - GC 최적화: 캐시 리스트 재사용
            // [GC Fix] Dictionary.Keys 대신 KeyValuePair 순회 — enumerator 할당 방지
            _sortedPlayerIdsCache.Clear();
            foreach (var kvp in inputs)
                _sortedPlayerIdsCache.Add(kvp.Key);
            _sortedPlayerIdsCache.Sort();

            foreach (int playerId in _sortedPlayerIdsCache)
            {
                byte[] commandData = inputs[playerId];
                if (commandData != null && commandData.Length > 0)
                {
                    _commandExecutor?.Invoke(tick, playerId, commandData);
                }
            }
        }

        #endregion
    }
}
