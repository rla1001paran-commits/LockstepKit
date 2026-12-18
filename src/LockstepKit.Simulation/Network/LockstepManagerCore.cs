using System;
using System.Collections.Generic;
using LockstepKit.Core;
using LockstepKit.Simulation.Deterministic;

namespace LockstepKit.Simulation.Network
{
    /// <summary>
    /// Lockstep 동기화 관리자 코어 (Pure C# - MonoBehaviour 의존성 없음)
    ///
    /// 입력 수집, 동기화, 틱 실행 담당
    /// 외부에서 Tick(deltaTime) 호출하여 업데이트
    /// 네트워크 전송은 콜백으로 위임
    /// </summary>
    public class LockstepManagerCore
    {

        // 설정
        private int _inputDelay;
        private int _maxWaitTicks;
        private float _timeoutSeconds;

        /// <summary>
        /// 입력 지연 (틱 수)
        /// </summary>
        public int InputDelay => _inputDelay;

        /// <summary>
        /// 현재 실행 틱 (확정된 틱)
        /// </summary>
        public int ExecutionTick { get; private set; }

        /// <summary>
        /// 입력 수집 틱 (ExecutionTick + InputDelay)
        /// </summary>
        public int InputTick => ExecutionTick + _inputDelay;

        /// <summary>
        /// Lockstep 실행 중 여부
        /// </summary>
        public bool IsRunning { get; private set; }

        /// <summary>
        /// 입력 대기 중 여부
        /// </summary>
        public bool IsWaitingForInput { get; private set; }

        // 입력 버퍼
        private InputBuffer _inputBuffer;

        // 현재 틱의 로컬 커맨드
        private byte[] _localCommands;

        // 플레이어 ID 목록
        private List<int> _playerIds = new List<int>();

        // 대기 시작 시간
        private float _waitStartTime;
        private float _currentTime; // 외부에서 주입받는 시간

        // 틱 레이트 (20Hz) — 단일 정의는 SimulationConst.TickRate
        private float _tickAccumulator = 0f;
        private float TickDelta => 1f / SimulationConst.TickRate;

        // 죽음의 나선(spiral of death) 방지: 한 프레임(Tick 1회)에 처리할 최대 틱 수.
        // 무거운 틱(과부하/알트탭/GC 스파이크)으로 처리가 실시간보다 느려져도 프레임당 틱을 상한 →
        // 에디터/게임 '프리즈' 대신 '슬로모션'으로 완만히 저하. 정상 배속(8x 포함) 대비 넉넉한 여유.
        private const int MaxCatchUpTicksPerFrame = 10;
        /// <summary>진단: 캐치업 상한에 도달한 누적 횟수(과부하 지표). Unity 층/워치독이 읽어 로깅 가능.</summary>
        public int CatchUpCappedCount { get; private set; }

        /// <summary>
        /// 현재 보간 계수 (0~1)
        /// </summary>
        public float InterpolationFactor => Math.Min(1f, Math.Max(0f, _tickAccumulator / TickDelta));

        // 이벤트
        public event Action<int> OnTickExecute;
        public event Action<int, Dictionary<int, byte[]>> OnTickInputsReady;
        public event Action<int> OnInputRequired;
        public event Action<int, List<int>> OnWaitingForPlayers;
        public event Action OnTimeout;

        // 콜백 (네트워크 전송용)
        private Action<int, int, byte[]> _sendTickInput;    // tick, playerId, data
        private Action<int, int, int> _sendTickInputAck;    // tick, playerId, targetPeerId
        private Func<int> _getLocalPlayerId;

        /// <summary>
        /// 생성자
        /// </summary>
        public LockstepManagerCore(int inputDelay = 3, int maxWaitTicks = 10, float timeoutSeconds = 5f)
        {
            _inputDelay = inputDelay;
            _maxWaitTicks = maxWaitTicks;
            _timeoutSeconds = timeoutSeconds;
        }

        #region 의존성 주입

        /// <summary>
        /// 네트워크 콜백 설정
        /// </summary>
        public void SetNetworkCallbacks(
            Action<int, int, byte[]> sendTickInput,
            Action<int, int, int> sendTickInputAck,
            Func<int> getLocalPlayerId)
        {
            _sendTickInput = sendTickInput;
            _sendTickInputAck = sendTickInputAck;
            _getLocalPlayerId = getLocalPlayerId;
        }

        #endregion

        #region 시작/정지

        /// <summary>
        /// 드라이버가 아닌 입력도 버퍼에 받는다 (<see cref="InputBuffer.AcceptNonDriverInputs"/>).
        /// 리플레이 재생만 켠다 — <see cref="StartLockstep"/> 전에 설정해야 첫 주입부터 적용된다.
        /// </summary>
        public bool AcceptNonDriverInputs { get; set; }

        /// <summary>
        /// Lockstep 시작
        /// </summary>
        public void StartLockstep(int inputDelay, int startTick, List<int> playerIds)
        {
            _inputDelay = inputDelay;
            _playerIds = new List<int>(playerIds);

            _inputBuffer = new InputBuffer(_playerIds) { AcceptNonDriverInputs = AcceptNonDriverInputs };

            ExecutionTick = startTick;
            IsRunning = true;
            IsWaitingForInput = false;
            _tickAccumulator = 0f;
            _currentTime = 0f;
        }

        /// <summary>
        /// Lockstep 정지
        /// </summary>
        public void Stop()
        {
            IsRunning = false;
            IsWaitingForInput = false;
            _inputBuffer?.Clear();
            _localCommands = null;
            _playerIds.Clear();
            _tickAccumulator = 0f;
            ExecutionTick = 0;
        }

        #endregion

        #region 틱 처리

        /// <summary>
        /// 프레임 업데이트 (외부에서 매 프레임 호출)
        /// </summary>
        /// <param name="deltaTime">프레임 경과 시간 (초)</param>
        /// <param name="currentTime">현재 시간 (타임아웃 계산용)</param>
        public void Tick(float deltaTime, float currentTime)
        {
            if (!IsRunning) return;

            _currentTime = currentTime;
            _tickAccumulator += deltaTime;

            // 누적된 시간만큼 틱 처리 — 단, 프레임당 상한(죽음의 나선/프리즈 방지).
            // 결정론 무관: ExecutionTick 은 ExecuteTick 당 1씩만 진행(틱 순서·개수·결과 불변).
            //   이 상한은 '로컬 실시간 페이싱'만 제한 → 과부하 시 프리즈 대신 슬로모션.
            int processed = 0;
            while (_tickAccumulator >= TickDelta)
            {
                if (processed >= MaxCatchUpTicksPerFrame)
                {
                    // 이번 프레임에 다 못 따라잡음 → 남은 backlog 을 상한으로 clamp(무한 이월/알트탭 폭주 방지).
                    float cap = MaxCatchUpTicksPerFrame * TickDelta;
                    if (_tickAccumulator > cap) _tickAccumulator = cap;
                    CatchUpCappedCount++;
                    break;
                }
                if (!TryProcessTick())
                {
                    // 입력이 아직 도착하지 않음 - 대기.
                    // 기다린 시간은 쌓지 않는다(1틱분만 남김). 쌓아 두면 시계가 앞선 쪽이 영영 앞선 채로
                    //   매 틱 상대 입력 도착 순간에만 진행하고, 진행률이 1에 고정돼 렌더 보간이 꺼진다
                    //   (= 게스트 이동 끊김). 버리면 앞선 쪽이 상대 속도로 물러나 입력 지연 예산이 회복된다.
                    // 결정론 무관: 틱 내용·순서·개수는 그대로, 로컬 실행 시점만 바뀐다.
                    if (_tickAccumulator > TickDelta) _tickAccumulator = TickDelta;
                    break;
                }
                _tickAccumulator -= TickDelta;
                processed++;
            }
        }

        /// <summary>
        /// [리플레이 점프] 시간 누적기를 거치지 않고 틱 1개를 즉시 실행한다. 입력이 없으면 false.
        ///
        /// 결정론 무관 — <see cref="Tick"/> 의 루프 본문과 같은 <see cref="TryProcessTick"/> 을 부르므로
        /// 틱의 순서·개수·내용은 그대로이고 '한 프레임에 몇 틱을 도는가' 만 달라진다(로컬 페이싱).
        /// 누적기는 비운다 — 점프가 끝난 뒤 남은 시간이 따라잡기 폭주로 이어지지 않게.
        /// </summary>
        public bool TryStepImmediate()
        {
            if (!IsRunning) return false;
            _tickAccumulator = 0f;
            return TryProcessTick();
        }

        /// <summary>[세이브 복원 시험] 그 틱의 입력 사본 (없으면 null). 버퍼는 건드리지 않는다.</summary>
        public Dictionary<int, byte[]> PeekInputsForTick(int tick)
        {
            var src = _inputBuffer?.GetInputsForTick(tick);
            return src != null ? new Dictionary<int, byte[]>(src) : null;
        }

        /// <summary>
        /// [리플레이 스냅샷 복원 전용 — H3-REPLAY 4-3] 다음에 실행할 틱을 정하고 입력 버퍼를 비운다.
        /// 호출부가 [executionTick, executionTick + 입력 지연) 의 입력을 다시 넣어야 한다 (재생은 파일에서 틱 번호로 꺼낸다).
        /// 틱 실행 도중(OnTickExecute 안)에는 부르지 않는다 — 프레임 시작, 틱을 돌리기 전에만.
        /// 일반 판·네트워크 판에서는 부르지 않는다.
        /// </summary>
        public void RewindForReplayRestore(int executionTick)
        {
            ExecutionTick = executionTick;
            _inputBuffer.Clear();
            _tickAccumulator = 0f;
            IsWaitingForInput = false;
        }

        /// <summary>
        /// 틱 처리 시도
        /// </summary>
        private bool TryProcessTick()
        {
            // 현재 틱의 모든 입력이 도착했는지 확인
            if (_inputBuffer.HasAllInputsForTick(ExecutionTick))
            {
                ExecuteTick();
                return true;
            }
            else
            {
                // 입력 대기
                if (!IsWaitingForInput)
                {
                    IsWaitingForInput = true;
                    _waitStartTime = _currentTime;
                }
                else
                {
                    // 타임아웃 체크
                    if (_currentTime - _waitStartTime > _timeoutSeconds)
                    {
                        OnTimeout?.Invoke();
                        // 타임아웃 후에도 계속 대기하도록 타이머 리셋
                        _waitStartTime = _currentTime;
                    }

                    // 누가 아직 입력을 보내지 않았는지 알림
                    var missing = _inputBuffer.GetMissingPlayers(ExecutionTick, _playerIds);
                    OnWaitingForPlayers?.Invoke(ExecutionTick, missing);
                }
                return false;
            }
        }

        /// <summary>
        /// 틱 실행
        /// </summary>
        private void ExecuteTick()
        {
            IsWaitingForInput = false;

            // 입력 데이터 가져오기
            var inputs = _inputBuffer.GetInputsForTick(ExecutionTick);

            // 입력 준비 이벤트
            OnTickInputsReady?.Invoke(ExecutionTick, inputs);

            // 틱 실행 이벤트
            OnTickExecute?.Invoke(ExecutionTick);

            // 오래된 입력 정리
            _inputBuffer.ClearUpToTick(ExecutionTick - _maxWaitTicks);

            // 다음 틱으로
            ExecutionTick++;

            // 다음 틱 입력 수집 요청
            OnInputRequired?.Invoke(InputTick);
        }

        #endregion

        #region 플레이어 관리

        /// <summary>
        /// 플레이어 제거 (연결 해제 시)
        /// </summary>
        public void RemovePlayer(int playerId)
        {
            if (_playerIds.Remove(playerId))
            {
                // 기존 버퍼의 드라이버 목록만 갱신 (버퍼 재생성 시 축적된 입력 소멸)
                _inputBuffer.SetDrivers(_playerIds);
            }
        }

        /// <summary>
        /// 현재 플레이어 목록
        /// </summary>
        public List<int> GetPlayerIds()
        {
            return new List<int>(_playerIds);
        }

        #endregion

        #region 입력 처리

        /// <summary>
        /// 로컬 입력 설정 및 전송
        /// </summary>
        public void SubmitInput(byte[] commandData)
        {
            SubmitInputForTick(InputTick, commandData);
        }

        /// <summary>
        /// 특정 틱에 입력 제출
        /// </summary>
        public void SubmitInputForTick(int targetTick, byte[] commandData)
        {
            int localPlayerId = _getLocalPlayerId?.Invoke() ?? 0;

            _localCommands = commandData;

            // 로컬 버퍼에 저장
            _inputBuffer.AddInput(targetTick, localPlayerId, commandData);

            // 네트워크 전송
            _sendTickInput?.Invoke(targetTick, localPlayerId, commandData);
        }

        /// <summary>
        /// 빈 입력 전송
        /// </summary>
        public void SubmitEmptyInput()
        {
            SubmitInput(Array.Empty<byte>());
        }

        /// <summary>
        /// 특정 틱에 빈 입력 전송
        /// </summary>
        public void SubmitEmptyInputForTick(int targetTick)
        {
            SubmitInputForTick(targetTick, Array.Empty<byte>());
        }

        /// <summary>
        /// 원격 입력 수신 (네트워크에서 호출)
        /// </summary>
        public void ReceiveInput(int tick, int playerId, byte[] commandData, int sourcePeerId, bool isHost)
        {
            // 입력 버퍼에 저장
            _inputBuffer.AddInput(tick, playerId, commandData);

            // 호스트면 ACK 전송
            if (isHost)
            {
                _sendTickInputAck?.Invoke(tick, playerId, sourcePeerId);
            }
        }

        /// <summary>
        /// 입력 ACK 수신 (네트워크에서 호출)
        /// </summary>
        public void ReceiveInputAck(int tick, int playerId)
        {
            // ACK 처리 (재전송 로직 등에 사용 가능)
        }

        #endregion

        #region 유틸리티

        /// <summary>
        /// 특정 틱의 입력 대기 상태
        /// </summary>
        public (int received, int total) GetInputStatus(int tick)
        {
            int received = _inputBuffer?.GetReceivedInputCount(tick) ?? 0;
            return (received, _playerIds.Count);
        }

        /// <summary>
        /// 현재 상태 정보
        /// </summary>
        public string GetStatusInfo()
        {
            var status = GetInputStatus(ExecutionTick);
            return $"Tick: {ExecutionTick}, Input: {status.received}/{status.total}, Waiting: {IsWaitingForInput}";
        }

        #endregion
    }
}
