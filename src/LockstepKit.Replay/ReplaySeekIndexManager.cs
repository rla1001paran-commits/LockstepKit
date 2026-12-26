using System;
using System.IO;
using System.Threading;
using LockstepKit.Core.Snapshot;

namespace LockstepKit.Replay
{
    /// <summary>리플레이 구간 이동(Seek) 인덱스 준비 상태.</summary>
    public enum SeekIndexState
    {
        Idle = 0,
        Building = 1,
        Ready = 2,
        Failed = 3,
        Cancelled = 4,
    }

    /// <summary>
    /// 리플레이 공유 경량화(꼬리 제거) + 열람 시 백그라운드 자동 구간 인덱스(<c>.lksnap</c>) 재생성 관리자.
    /// <para>
    /// 운영 흐름:<br/>
    /// 1) 로컬 녹화본: 스냅샷 꼬리 유지 → <see cref="AttachOrRebuildAsync"/> 호출 시 즉시 <see cref="SeekIndexState.Ready"/>.<br/>
    /// 2) 공유·업로드본: <see cref="ExportShareableReplay"/>로 꼬리 제거(60~80%+ 절감).<br/>
    /// 3) 공유본 열람 시: 본문 로드(~8ms)로 즉시 재생 시작 + 백그라운드 스레드(<see cref="ThreadPriority.BelowNormal"/>)가
    ///    옆에 <c>.lksnap</c> 캐시를 생성 → 완료 즉시 타임라인 구간 이동(Seek) 활성화.
    /// </para>
    /// </summary>
    public sealed class ReplaySeekIndexManager : IDisposable
    {
        private readonly object _sync = new object();
        private ReplaySnapshotFile.Reader _reader;
        private CancellationTokenSource _cts;
        private Thread _worker;
        private bool _disposed;

        public SeekIndexState State { get; private set; } = SeekIndexState.Idle;
        public int BuiltTicks { get; private set; }
        public int TotalTicks { get; private set; }
        public float Progress => TotalTicks > 0 ? Math.Min(1f, (float)BuiltTicks / TotalTicks) : (State == SeekIndexState.Ready ? 1f : 0f);
        public string LastError { get; private set; }
        public ReplaySnapshotFile.RebuildResult LastRebuildResult { get; private set; }

        public bool IsSeekReady
        {
            get { lock (_sync) return State == SeekIndexState.Ready && _reader != null; }
        }

        /// <summary>백그라운드 재생성(또는 즉시 로드)으로 구간 이동이 준비되었을 때 호출됩니다.</summary>
        public event Action<ReplaySnapshotFile.RebuildResult> SeekReady;

        /// <summary>공유·서버 업로드용 경량 리플레이 내보내기 (스냅샷 꼬리 제거). 절약된 바이트 수를 반환합니다.</summary>
        public static long ExportShareableReplay(string srcReplayPath, string dstReplayPath)
        {
            return ReplaySnapshotFile.StripSnapshotBlockToFile(srcReplayPath, dstReplayPath);
        }

        /// <summary>
        /// 리플레이 파일에 대해 구간 이동 인덱스를 즉시 열거나(꼬리/사이드카가 이미 있을 때),
        /// 없으면 백그라운드 스레드에서 <c>.lksnap</c> 캐시를 재생성합니다.
        /// <para>⚠️ <paramref name="initWorld"/>는 메인 재생 월드와 독립된 새 <c>SimulationWorld</c> 인스턴스를 생성해야 합니다.</para>
        /// </summary>
        public bool AttachOrRebuildAsync(
            string replayPath,
            int intervalTicks,
            Action<ReplayData> initWorld,
            Action<int, ReplayPlayerCore> stepTick,
            Action<SnapshotWriter> writeSnapshot)
        {
            Cancel();

            if (string.IsNullOrEmpty(replayPath) || !File.Exists(replayPath))
            {
                lock (_sync)
                {
                    State = SeekIndexState.Failed;
                    LastError = "리플레이 파일 없음";
                }
                return false;
            }

            // 1) 이미 꼬리 또는 .lksnap 캐시가 존재하면 즉시 Ready
            var existing = ReplaySnapshotFile.Reader.OpenForReplay(replayPath, out _);
            if (existing != null)
            {
                lock (_sync)
                {
                    _reader = existing;
                    State = SeekIndexState.Ready;
                    BuiltTicks = existing.Entries.Count > 0 ? existing.Entries[existing.Entries.Count - 1].Tick : 0;
                    TotalTicks = BuiltTicks;
                    LastError = null;
                    LastRebuildResult = new ReplaySnapshotFile.RebuildResult
                    {
                        Ok = true,
                        SnapshotCount = existing.Entries.Count,
                        OutputPath = replayPath,
                    };
                }
                SeekReady?.Invoke(LastRebuildResult);
                return true;
            }

            // 2) 꼬리가 없으면 백그라운드 저우선순위 스레드에서 .lksnap 재생성
            var cts = new CancellationTokenSource();
            lock (_sync)
            {
                if (_disposed) { cts.Dispose(); return false; }
                _cts = cts;
                State = SeekIndexState.Building;
                BuiltTicks = 0;
                TotalTicks = 0;
                LastError = null;
            }

            var worker = new Thread(() =>
            {
                var res = ReplaySnapshotFile.RebuildForReplay(
                    replayPath,
                    intervalTicks,
                    initWorld,
                    stepTick,
                    writeSnapshot,
                    appendToReplay: false,
                    ct: cts.Token,
                    onProgress: (done, total) =>
                    {
                        BuiltTicks = done;
                        TotalTicks = total;
                    });

                if (cts.IsCancellationRequested)
                {
                    lock (_sync)
                    {
                        if (_cts == cts) State = SeekIndexState.Cancelled;
                    }
                    return;
                }

                if (!res.Ok)
                {
                    lock (_sync)
                    {
                        if (_cts == cts)
                        {
                            State = SeekIndexState.Failed;
                            LastError = res.Error;
                            LastRebuildResult = res;
                        }
                    }
                    return;
                }

                var rebuiltReader = ReplaySnapshotFile.Reader.OpenForReplay(replayPath, out string openErr);
                bool notify = false;
                lock (_sync)
                {
                    if (_cts == cts && !_disposed)
                    {
                        LastRebuildResult = res;
                        if (rebuiltReader != null)
                        {
                            _reader = rebuiltReader;
                            BuiltTicks = res.TotalTicks;
                            TotalTicks = res.TotalTicks;
                            State = SeekIndexState.Ready;
                            LastError = null;
                            notify = true;
                        }
                        else
                        {
                            State = SeekIndexState.Failed;
                            LastError = openErr ?? "재생성된 스냅샷 열기 실패";
                        }
                    }
                }
                if (notify) SeekReady?.Invoke(res);
            })
            {
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal,
                Name = "LockstepKit.ReplaySeekIndexBuilder",
            };

            lock (_sync) _worker = worker;
            worker.Start();
            return true;
        }

        /// <summary>
        /// 목표 틱(<paramref name="targetTick"/>) 직전의 복원용 스냅샷을 조립해 반환합니다.
        /// 반환된 버퍼의 복원 후 다음 실행할 틱은 <paramref name="snapshotTick"/> + 1 입니다.
        /// </summary>
        public bool TryBuildSnapshotForTick(
            int targetTick,
            out byte[] snapshotCopy,
            out int snapshotLength,
            out int snapshotTick,
            out string error)
        {
            snapshotCopy = null;
            snapshotLength = 0;
            snapshotTick = -1;
            error = null;

            lock (_sync)
            {
                if (State != SeekIndexState.Ready || _reader == null)
                {
                    error = State == SeekIndexState.Building ? "구간 인덱스 생성 중" : (LastError ?? "구간 인덱스 없음");
                    return false;
                }

                int idx = _reader.IndexFor(targetTick);
                if (idx < 0)
                {
                    error = $"틱 {targetTick} 이전 스냅샷 없음";
                    return false;
                }

                byte[] buf = _reader.Build(idx, out int len, out error);
                if (buf == null) return false;

                snapshotCopy = new byte[len];
                Buffer.BlockCopy(buf, 0, snapshotCopy, 0, len);
                snapshotLength = len;
                snapshotTick = _reader.Entries[idx].Tick;
                return true;
            }
        }

        /// <summary>진행 중인 백그라운드 재생성을 중단하고 현재 리더를 해제합니다.</summary>
        public void Cancel()
        {
            CancellationTokenSource oldCts;
            Thread oldWorker;
            lock (_sync)
            {
                oldCts = _cts;
                oldWorker = _worker;
                _cts = null;
                _worker = null;
                _reader = null;
                if (State == SeekIndexState.Building) State = SeekIndexState.Cancelled;
            }

            if (oldCts != null)
            {
                try { oldCts.Cancel(); } catch { }
            }
            if (oldWorker != null && oldWorker.IsAlive && oldWorker != Thread.CurrentThread)
            {
                oldWorker.Join(2000);
            }
            oldCts?.Dispose();
        }

        public void Dispose()
        {
            lock (_sync) _disposed = true;
            Cancel();
        }
    }
}
