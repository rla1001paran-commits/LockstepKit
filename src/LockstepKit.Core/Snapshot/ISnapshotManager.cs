namespace LockstepKit.Core.Snapshot
{
    /// <summary>
    /// 리플레이 스냅샷(구간 이동·이어가기)에 상태를 직렬화하는 시스템 인터페이스.
    /// <see cref="WriteSnapshot"/>과 <see cref="ReadSnapshot"/>은 반드시 동일한 순서로 읽고 써야 합니다.
    /// </summary>
    public interface ISnapshotManager
    {
        void WriteSnapshot(SnapshotWriter w);
        void ReadSnapshot(SnapshotReader r);
    }
}
