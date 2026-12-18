using LockstepKit.Core.Snapshot;

namespace LockstepKit.Simulation
{
    /// <summary>
    /// 새 RTS의 각 게임 시스템(유닛·건물·자원·길찾기·AI·전투 등)이 락스텝 월드에 등록할 때 구현하는 인터페이스.
    /// <see cref="SimulationWorld"/>가 <see cref="Order"/> 오름차순으로 결정론적 틱 실행·상태 해시·스냅샷·리셋을 수행합니다.
    /// </summary>
    public interface ISimSystem : ISnapshotManager
    {
        /// <summary>시스템 식별 이름 (Desync 리포트 및 스냅샷 세그먼트 키로 사용).</summary>
        string Name { get; }

        /// <summary>틱 실행 우선순위 (작을수록 먼저 실행). 동일 Order일 경우 Name 서수 순.</summary>
        int Order { get; }

        /// <summary>네트워크 게임 시작 전 결정론적 초기 상태로 리셋.</summary>
        void ResetForSimulation();

        /// <summary>고정 틱 진행.</summary>
        void UpdateTick(int tick);

        /// <summary>이 시스템의 결정론 상태 해시 (읽기 전용 — 부작용/lazy 생성 금지).</summary>
        uint ComputeStateHash();

        /// <summary>Desync 발생 시 진단용 상태 요약 문자열.</summary>
        string DescribeState();
    }
}
