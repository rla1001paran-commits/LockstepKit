using System;

namespace LockstepKit.Core.Snapshot
{
    /// <summary>
    /// 스냅샷 직렬화에서 의도적으로 제외하는 필드 표시.
    /// <see cref="SnapshotCoverage"/> 누락 검사에서 제외됩니다.
    /// </summary>
    [AttributeUsage(AttributeTargets.Field, AllowMultiple = false, Inherited = false)]
    public sealed class SnapshotSkipAttribute : Attribute
    {
        public string Reason { get; }

        public SnapshotSkipAttribute(string reason)
        {
            Reason = reason;
        }
    }
}
