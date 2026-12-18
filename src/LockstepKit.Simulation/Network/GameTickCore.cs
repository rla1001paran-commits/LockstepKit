using System;
using LockstepKit.Core;
using LockstepKit.Simulation.Deterministic;

namespace LockstepKit.Simulation.Network
{
    /// <summary>
    /// 틱 기반 시간 관리 시스템 코어 (Pure C# - MonoBehaviour 의존성 없음)
    ///
    /// Lockstep 동기화를 위한 결정론적 시간 관리 — 틱 번호 카운터 + OnTick.
    /// 틱은 락스텝만 진행한다(<see cref="AdvanceTickManually"/>, 입력이 다 모였을 때 1틱씩).
    /// [H3-REFAC 2026-12-09] 프레임 시간으로 틱을 돌리던 자유 진행(Tick(deltaTime) 누적기 · StartGame/Pause/Resume ·
    ///   보간 계수 · Pre/PostTick · 변환 유틸)은 삭제했다 — 켜는 진입점(GameSimulation.StartGame)이 호출처 0 이었고,
    ///   켜졌다면 락스텝과 이중으로 틱이 진행됐다(감사 §5-5 ★). 다시 만들지 않는다.
    /// </summary>
    public class GameTickCore
    {

        // 틱 설정
        private float _tickRate;

        /// <summary>
        /// 현재 틱 번호 (게임 시작 시 0부터 시작)
        /// </summary>
        public int CurrentTick { get; private set; }

        /// <summary>
        /// 틱 간격 (초 단위)
        /// </summary>
        public float TickDelta => 1f / _tickRate;

        /// <summary>
        /// 틱 레이트 (Hz)
        /// </summary>
        public float TickRate => _tickRate;

        /// <summary>
        /// 게임 경과 시간 (틱 기반, 초 단위)
        /// </summary>
        public float GameTime => CurrentTick * TickDelta;

        // 이벤트 — 틱 실행 (락스텝 AdvanceTickManually 에서만 발생)
        public event Action<int> OnTick;

        /// <summary>
        /// 생성자
        /// </summary>
        /// <param name="tickRate">틱 레이트 (Hz), 기본 20Hz</param>
        public GameTickCore(float tickRate = SimulationConst.TickRate)   // H3-REFAC 단일 출처
        {
            _tickRate = tickRate;
            CurrentTick = 0;
        }

        /// <summary>
        /// 단일 틱 처리
        /// </summary>
        private void ProcessTick()
        {
            OnTick?.Invoke(CurrentTick);
            CurrentTick++;
        }

        /// <summary>
        /// 게임 정지 및 초기화
        /// </summary>
        public void StopGame()
        {
            CurrentTick = 0;
        }

        /// <summary>
        /// 특정 틱으로 강제 설정
        /// </summary>
        public void SetTick(int tick)
        {
            CurrentTick = tick;
        }

        /// <summary>
        /// 수동 틱 진행 (Lockstep 모드용)
        /// </summary>
        public void AdvanceTickManually()
        {
            ProcessTick();
        }
    }
}
