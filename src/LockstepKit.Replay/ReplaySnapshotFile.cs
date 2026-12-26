using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using LockstepKit.Core.Snapshot;

namespace LockstepKit.Replay
{
    /// <summary>
    /// 리플레이 구간 정보 (H3-REPLAY 녹화기 연결) — <b>리플레이 파일 끝에 덧붙인다</b> (11-17 사용자 결정: 41분 판 합계 3.9MB → 통째로 공유 데이터).
    ///
    /// 파일 = [리플레이 본문(경량 바이너리+Deflate)] [구간 정보 블록] [long 블록 시작 위치] ["LKSNAPFT"]
    ///   · 리플레이 본문·형식·버전은 그대로다 — 읽는 쪽(<see cref="ReplaySerializer"/>)이 꼬리를 잘라 본문만 읽는다 (<see cref="ReplayLength"/>)
    ///   · 파일이 하나라 공유 폴더 복사·드라이브 업로드·삭제·보관 정리가 따로 손댈 것 없이 구간 정보까지 같이 다룬다
    ///   · 꼬리가 없는 예전 리플레이는 그대로 읽힌다 (구간 이동만 없다). 시험 중 만든 별도 파일(.sywsnap)도 읽는다
    ///   ⚠️ 파이썬으로 본문을 풀 때는 <c>msgpack.unpackb</c> 가 남는 바이트를 거부한다 → 꼬리를 먼저 잘라 낸다
    ///
    /// 블록 형식 (리틀 엔디언, 판 번호 = FORMAT):
    ///   머리 = "LKSNAP01"(8B) · int 형식 · long 녹화 시각(UnixSec) · int 시드 · int 간격(틱)
    ///   항목 = int 틱 · int 원본 길이 · int GZip 길이 · GZip 바이트   (첫 항목 = 기준본, 이후 = 앞 항목 대비 변화분 — <see cref="SnapshotDelta"/>)
    ///   스냅샷은 틱 T 처리 직후 상태다 → 복원하면 다음에 실행할 틱은 T+1.
    /// 판 식별 = 녹화 시각 + 시드 (리플레이 머리와 같아야 쓴다 — 다른 판 구간 정보로 복원하면 엉뚱한 월드가 된다).
    /// </summary>
    public static class ReplaySnapshotFile
    {
        public const string EXTENSION = ".lksnap";
        /// <summary>
        /// 블록 형식 = 월드 쓰기(WriteWorld) 내용까지 포함한 판. 스냅샷에 항목을 더하거나 빼면 올린다 —
        /// 이전 판 구간 정보는 '형식 다름' 으로 깨끗이 거부된다(리플레이 재생은 그대로, 구간 이동만 없음).
        ///   1 = 첫 판 (11-17) · 2 = 대열 표식 번호(FormationPlanner) 정적 상태 추가 (11-17) · 3 = AI 전원 상태 추가 (11-17, H3-SAVE)
        ///   4 = 매니저 개수 + 매니저마다 이름·길이 머리 (11-17 — 녹화 때와 복원 때 매니저 목록이 달라도 읽힌다)
        ///   5 = 판 기록(MatchStats — 관전 분석 그래프·수입·손실·사건) 구간 'X' 추가 (11-25).
        ///       4 도 계속 읽는다 — 그 판은 구간 이동 때 판 기록을 되살리지 못하고 이동 시점 뒤만 잘라 낸다
        ///   6 = 지연 데미지 항목에 아군 광역 피해 여부(hitsAllies) 추가 (12-01, H3-SPLASH).
        ///       4·5 는 거부 — 항목 안에 칸이 늘어 예전 판을 읽으면 한 칸씩 어긋난다. 그 판들은 리플레이 버전 16 으로 이미 관전 불가
        ///   7 = 채집 상태에 탐색 기준 칸(_searchOriginX/Y) 추가 (12-08, JU5-27).
        ///       6 은 거부 — 항목 안에 칸이 늘어 한 칸씩 어긋난다. 그 판들은 리플레이 버전 26 으로 이미 관전 불가
        ///   8 = AI 상태에 본영 재건 비용 부족 시작 틱(_mainBaseFundSince) 추가 (12-09, JU5-15).
        ///       7 은 거부 — 7 은 12-08 에 생겨 유저 판에 나간 적이 없다(같은 패치 안 → 유저에겐 6 → 8 한 번)
        ///   9 = AI 상태에 본영 후퇴 발행 표시(_heroBaseRetreatSent) · 지연 데미지 항목 순번(seq)과 다음 순번 추가 (12-09, H3-REFAC 감사 1단계).
        ///       8 은 거부 — 8 은 12-09 에 생겨 유저 판에 나간 적이 없다(같은 패치 안 → 유저에겐 6 → 9 한 번)
        ///   10 = 장수 장비 칸에 소모품 영구 보너스(consumableHpBonus · consumableMpBonus) 추가 (12-10, H3-EQUIP E-4).
        ///       유닛 항목의 불 막이 표시(_encourageFireproof, 12-09 E-3)도 이 판에 함께 든다.
        ///       유닛 매니저의 폭뢰격(BombBlasts, E-4) · 공중탄(AirShells, 12-10) 진행 상태도 이 판에 함께 든다.
        ///       9 는 거부 — 9 는 12-09 에 생겨 유저 판에 나간 적이 없다(같은 패치 안 → 유저에겐 6 → 10 한 번)
        ///   11 = 트리거 정적 상태에 생산 · 건설 목록 숨김 표(_listHidden) 추가 (12-10, H3-GUNYOUNG 목록 ON/OFF).
        ///       10 은 거부 — 10 은 12-10 에 생겨 유저 판에 나간 적이 없다(같은 패치 안 → 유저에겐 6 → 11 한 번)
        ///   12 = 트리거 정적 상태에 타이머(_timerLeft · _timerDur · _timerMode) 추가 (12-10, H3-GUNYOUNG 타이머).
        ///       11 은 거부 — 11 은 12-10 에 생겨 유저 판에 나간 적이 없다(같은 패치 안 → 유저에겐 6 → 12 한 번)
        /// </summary>
        public const int FORMAT = 12;
        /// <summary>판 기록 구간이 들어간 첫 형식.</summary>
        public const int FORMAT_MATCH_STATS = 5;
        /// <summary>읽을 수 있는 가장 오래된 형식 — 그 아래는 '형식 다름' 으로 거부(재생은 되고 구간 이동만 없음).</summary>
        public const int MIN_READ_FORMAT = 12;
        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("LKSNAP01");
        private static readonly byte[] FooterMagic = Encoding.ASCII.GetBytes("LKSNAPFT");
        private const int FooterSize = 8 + 8;   // long 블록 시작 위치 + 표식

        /// <summary>파일 끝에 구간 정보가 붙어 있으면 그 시작 위치(= 리플레이 본문 길이), 없으면 -1.</summary>
        public static long FindBlock(byte[] file)
        {
            if (file == null || file.Length < FooterSize + Magic.Length) return -1;
            int tail = file.Length - FooterMagic.Length;
            for (int i = 0; i < FooterMagic.Length; i++) if (file[tail + i] != FooterMagic[i]) return -1;
            long off = BitConverter.ToInt64(file, file.Length - FooterSize);
            if (off <= 0 || off > file.Length - FooterSize - Magic.Length) return -1;
            for (int i = 0; i < Magic.Length; i++) if (file[off + i] != Magic[i]) return -1;
            return off;
        }

        /// <summary>리플레이 본문 길이 — 구간 정보 꼬리가 있으면 그 앞까지, 없으면 전체.</summary>
        public static int ReplayLength(byte[] file)
        {
            long off = FindBlock(file);
            return off > 0 ? (int)off : (file?.Length ?? 0);
        }

        /// <summary>리플레이 경로 → 구간 정보 경로.</summary>
        public static string PathFor(string replayPath) => string.IsNullOrEmpty(replayPath) ? null : Path.ChangeExtension(replayPath, EXTENSION);

        /// <summary>리플레이 바이트 배열에 구간 정보 스냅샷 꼬리가 붙어 있는지 여부.</summary>
        public static bool HasSnapshotBlock(byte[] file) => FindBlock(file) > 0;

        /// <summary>리플레이 파일에 구간 정보 스냅샷 꼬리가 붙어 있는지 여부.</summary>
        public static bool HasSnapshotBlock(string replayPath)
        {
            if (string.IsNullOrEmpty(replayPath) || !File.Exists(replayPath)) return false;
            return HasSnapshotBlock(File.ReadAllBytes(replayPath));
        }

        /// <summary>
        /// 리플레이 바이트에서 스냅샷 꼬리(<c>LKSNAPFT</c>)를 제거한 본문 전용 바이트를 반환합니다.
        /// 꼬리가 없으면 원본 배열을 그대로 반환합니다.
        /// </summary>
        public static byte[] StripSnapshotBlock(byte[] file)
        {
            if (file == null || file.Length == 0) return Array.Empty<byte>();
            long off = FindBlock(file);
            if (off <= 0) return file;
            var stripped = new byte[off];
            Buffer.BlockCopy(file, 0, stripped, 0, (int)off);
            return stripped;
        }

        /// <summary>
        /// 리플레이 파일에서 스냅샷 꼬리를 제거해 <paramref name="dstReplayPath"/>에 저장합니다.
        /// 원본과 대상 경로가 같으면 제자리에서 덮어씁니다. 반환값은 절약된 바이트 수(꼬리가 없었으면 0).
        /// </summary>
        public static long StripSnapshotBlockToFile(string srcReplayPath, string dstReplayPath)
        {
            if (string.IsNullOrEmpty(srcReplayPath) || !File.Exists(srcReplayPath))
                throw new FileNotFoundException("리플레이 파일을 찾을 수 없습니다.", srcReplayPath);
            if (string.IsNullOrEmpty(dstReplayPath))
                throw new ArgumentException("대상 경로가 비어 있습니다.", nameof(dstReplayPath));

            byte[] original = File.ReadAllBytes(srcReplayPath);
            long off = FindBlock(original);
            string dstDir = Path.GetDirectoryName(Path.GetFullPath(dstReplayPath));
            if (!string.IsNullOrEmpty(dstDir)) Directory.CreateDirectory(dstDir);

            if (off <= 0)
            {
                if (!string.Equals(Path.GetFullPath(srcReplayPath), Path.GetFullPath(dstReplayPath), StringComparison.OrdinalIgnoreCase))
                    File.WriteAllBytes(dstReplayPath, original);
                return 0;
            }

            long saved = original.Length - off;
            using (var fs = new FileStream(dstReplayPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(original, 0, (int)off);
            }
            return saved;
        }

        /// <summary>꼬리 제거 리플레이의 구간 스냅샷 재생성 결과 및 소요 시간 계측치.</summary>
        public struct RebuildResult
        {
            public bool Ok;
            public string Error;
            public int TotalTicks;
            public int SnapshotCount;
            public long ReplayBodyBytes;
            public long SnapshotBytes;
            public long DeserializeMs;
            public long SimElapsedMs;
            public long SnapshotWriteMs;
            public long TotalElapsedMs;
            public string OutputPath;
        }

        /// <summary>
        /// 스냅샷 꼬리가 없는 리플레이 파일을 고속 리시뮬레이션하여 구간 이동용 스냅샷을 재생성합니다.
        /// <para>
        /// - <paramref name="appendToReplay"/>가 <c>false</c>(기본)이면 별도 캐시 파일(<see cref="PathFor"/>, <c>.lksnap</c>)로 저장하여
        ///   공유용 리플레이 본문 크기를 작게 유지합니다. (<see cref="Reader.OpenForReplay"/>가 자동으로 <c>.lksnap</c>을 읽습니다.)<br/>
        /// - <paramref name="appendToReplay"/>가 <c>true</c>이면 리플레이 파일 끝에 블록+꼬리를 덧붙입니다.
        /// </para>
        /// </summary>
        public static RebuildResult RebuildForReplay(
            string replayPath,
            int intervalTicks,
            Action<ReplayData> initWorld,
            Action<int, ReplayPlayerCore> stepTick,
            Action<SnapshotWriter> writeSnapshot,
            bool appendToReplay = false,
            CancellationToken ct = default,
            Action<int, int> onProgress = null)
        {
            var res = new RebuildResult();
            var totalSw = Stopwatch.StartNew();

            if (string.IsNullOrEmpty(replayPath) || !File.Exists(replayPath))
            {
                res.Error = "리플레이 파일 없음";
                return res;
            }
            if (intervalTicks <= 0) intervalTicks = 600;
            if (initWorld == null || stepTick == null || writeSnapshot == null)
            {
                res.Error = "필수 콜백(initWorld/stepTick/writeSnapshot) 누락";
                return res;
            }

            string tempPath = replayPath + ".rebuild.tmp";
            try
            {
                var deserSw = Stopwatch.StartNew();
                byte[] fileBytes = File.ReadAllBytes(replayPath);
                res.ReplayBodyBytes = ReplayLength(fileBytes);
                ReplayData data = ReplaySerializer.Deserialize(fileBytes);
                if (data == null)
                {
                    res.Error = "리플레이 역직렬화 실패";
                    return res;
                }
                var player = new ReplayPlayerCore();
                if (!player.Load(data))
                {
                    res.Error = "리플레이 드라이버 로드 실패";
                    return res;
                }
                deserSw.Stop();
                res.DeserializeMs = deserSw.ElapsedMilliseconds;

                int startTick = data.Start.StartTick;
                int finalTick = data.FinalTick;
                res.TotalTicks = Math.Max(0, finalTick - startTick + 1);

                initWorld(data);

                var writer = new Writer(tempPath, data.RecordedAtUnixSec, unchecked((int)data.Start.RandomSeed), intervalTicks);
                var delta = new SnapshotDelta();
                var snapWriter = new SnapshotWriter(64 * 1024);
                var segs = new List<SnapshotDelta.Seg>(1);
                var simSw = new Stopwatch();
                var snapSw = new Stopwatch();

                for (int t = startTick; t <= finalTick; t++)
                {
                    ct.ThrowIfCancellationRequested();

                    simSw.Start();
                    stepTick(t, player);
                    simSw.Stop();

                    bool isInterval = ((t - startTick) % intervalTicks == 0) || (t == finalTick);
                    if (isInterval)
                    {
                        snapSw.Start();
                        snapWriter.Reset();
                        writeSnapshot(snapWriter);

                        segs.Clear();
                        segs.Add(new SnapshotDelta.Seg { Key = "world", Start = 0, Len = snapWriter.Length });
                        byte[] encoded = delta.Encode(snapWriter.Buffer, segs, out int deltaLen);
                        delta.SetPrev(snapWriter.Buffer, snapWriter.Length, segs);

                        byte[] copy = new byte[deltaLen];
                        Buffer.BlockCopy(encoded, 0, copy, 0, deltaLen);
                        writer.Enqueue(t, copy, deltaLen);
                        res.SnapshotCount++;
                        snapSw.Stop();
                        onProgress?.Invoke(t - startTick, res.TotalTicks);
                    }
                }

                snapSw.Start();
                if (appendToReplay)
                {
                    long blockLen = writer.Finish(replayPath);
                    if (blockLen < 0 || writer.Error != null)
                    {
                        res.Error = writer.Error ?? "스냅샷 꼬리 덧붙이기 실패";
                        return res;
                    }
                    res.SnapshotBytes = blockLen;
                    res.OutputPath = replayPath;
                }
                else
                {
                    string sidecarPath = PathFor(replayPath);
                    long blockLen = writer.FinishToSidecar(sidecarPath);
                    if (blockLen < 0 || writer.Error != null)
                    {
                        res.Error = writer.Error ?? "스냅샷 사이드카 저장 실패";
                        return res;
                    }
                    res.SnapshotBytes = blockLen;
                    res.OutputPath = sidecarPath;
                }
                snapSw.Stop();

                totalSw.Stop();
                res.SimElapsedMs = simSw.ElapsedMilliseconds;
                res.SnapshotWriteMs = snapSw.ElapsedMilliseconds;
                res.TotalElapsedMs = totalSw.ElapsedMilliseconds;
                res.Ok = true;
                return res;
            }
            catch (OperationCanceledException)
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                res.Error = "취소됨";
                return res;
            }
            catch (Exception ex)
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                res.Error = ex.GetType().Name + ": " + ex.Message;
                return res;
            }
        }

        #region 쓰기 (녹화 중)

        /// <summary>
        /// 녹화 중 쓰기 — 메인 스레드는 변화분(원본)을 넘기기만 하고, 압축·파일 쓰기는 작업 스레드가 한다.
        /// 녹화가 끝나면 <see cref="Finish"/> 로 임시 파일을 리플레이 옆 이름으로 옮긴다.
        /// </summary>
        public sealed class Writer
        {
            private struct Job { public int Tick; public byte[] Raw; public int Len; public int GzRawLen; }   // GzRawLen ≥ 0 = 이미 압축된 항목

            private readonly string _tempPath;
            private readonly FileStream _fs;
            private readonly BlockingCollection<Job> _queue = new BlockingCollection<Job>(new ConcurrentQueue<Job>());
            private readonly Thread _thread;
            private volatile string _error;

            public int Entries { get; private set; }
            public long BytesWritten;   // 작업 스레드가 쓴다 (Interlocked)
            public string Error => _error;

            public Writer(string tempPath, long recordedAt, int seed, int intervalTicks)
            {
                _tempPath = tempPath;
                Directory.CreateDirectory(Path.GetDirectoryName(tempPath));
                _fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.Read);
                var bw = new BinaryWriter(_fs, Encoding.UTF8, true);
                bw.Write(Magic);
                bw.Write(FORMAT);
                bw.Write(recordedAt);
                bw.Write(seed);
                bw.Write(intervalTicks);
                bw.Flush();
                _thread = new Thread(Run) { IsBackground = true, Name = "LockstepKit.ReplaySnapshotWriter" };
                _thread.Start();
            }

            /// <summary>[이어 녹화] 앞 판의 압축된 항목을 그대로 넣는다 (다시 압축하지 않는다).</summary>
            public void EnqueueCompressed(int tick, int rawLen, byte[] gz)
            {
                if (_error != null || _queue.IsAddingCompleted) return;
                Entries++;
                _queue.Add(new Job { Tick = tick, Raw = gz, Len = gz.Length, GzRawLen = rawLen });
            }

            /// <summary>메인 스레드 — 변화분을 넘긴다 (raw 는 넘긴 뒤 건드리지 않는다).</summary>
            public void Enqueue(int tick, byte[] raw, int len)
            {
                if (_error != null || _queue.IsAddingCompleted) return;
                Entries++;
                _queue.Add(new Job { Tick = tick, Raw = raw, Len = len, GzRawLen = -1 });
            }

            private void Run()
            {
                try
                {
                    var ms = new MemoryStream(256 * 1024);
                    var bw = new BinaryWriter(_fs, Encoding.UTF8, true);
                    foreach (var job in _queue.GetConsumingEnumerable())
                    {
                        if (job.GzRawLen >= 0)
                        {
                            bw.Write(job.Tick); bw.Write(job.GzRawLen); bw.Write(job.Len); bw.Write(job.Raw, 0, job.Len);
                            bw.Flush(); _fs.Flush();
                            Interlocked.Add(ref BytesWritten, 12 + job.Len);
                            continue;
                        }
                        ms.SetLength(0);
                        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, true)) gz.Write(job.Raw, 0, job.Len);
                        bw.Write(job.Tick);
                        bw.Write(job.Len);
                        bw.Write((int)ms.Length);
                        bw.Write(ms.GetBuffer(), 0, (int)ms.Length);
                        bw.Flush();
                        _fs.Flush();
                        Interlocked.Add(ref BytesWritten, 12 + ms.Length);
                    }
                }
                catch (Exception e)
                {
                    _error = e.GetType().Name + ": " + e.Message;
                }
            }

            /// <summary>
            /// 녹화 끝 — 남은 압축을 기다리고 닫는다. <paramref name="replayPath"/> 가 있으면 그 리플레이 파일 끝에 블록 + 꼬리를 덧붙이고,
            /// null 이면(저장 안 한 판) 버린다. 임시 파일은 어느 쪽이든 지운다. 반환 = 덧붙인 블록 크기 (실패·버림 시 -1).
            /// </summary>
            public long Finish(string replayPath)
            {
                _queue.CompleteAdding();
                if (!_thread.Join(10000)) _error = _error ?? "압축 스레드가 10초 안에 끝나지 않음";
                try { _fs.Flush(); _fs.Dispose(); } catch (Exception) { }
                try
                {
                    if (string.IsNullOrEmpty(replayPath) || _error != null || Entries == 0 || !File.Exists(replayPath))
                        return -1;
                    byte[] block = File.ReadAllBytes(_tempPath);
                    using (var fs = new FileStream(replayPath, FileMode.Append, FileAccess.Write))
                    {
                        long off = fs.Position;   // = 리플레이 본문 길이
                        fs.Write(block, 0, block.Length);
                        fs.Write(BitConverter.GetBytes(off), 0, 8);
                        fs.Write(FooterMagic, 0, FooterMagic.Length);
                    }
                    return block.Length;
                }
                catch (Exception e)
                {
                    _error = _error ?? (e.GetType().Name + ": " + e.Message);
                    return -1;
                }
                finally
                {
                    try { File.Delete(_tempPath); } catch (Exception) { }
                }
            }

            /// <summary>
            /// 녹화/재생성 끝 — 압축 스레드를 마무리하고 임시 파일을 별도 사이드카(<c>.lksnap</c>) 경로로 이동합니다.
            /// 원본 리플레이 파일을 건드리지 않아 공유용 경량 본문을 유지할 수 있습니다.
            /// </summary>
            public long FinishToSidecar(string sidecarPath)
            {
                _queue.CompleteAdding();
                if (!_thread.Join(10000)) _error = _error ?? "압축 스레드가 10초 안에 끝나지 않음";
                try { _fs.Flush(); _fs.Dispose(); } catch (Exception) { }
                try
                {
                    if (string.IsNullOrEmpty(sidecarPath) || _error != null || Entries == 0 || !File.Exists(_tempPath))
                    {
                        try { File.Delete(_tempPath); } catch (Exception) { }
                        return -1;
                    }
                    string dir = Path.GetDirectoryName(Path.GetFullPath(sidecarPath));
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    if (File.Exists(sidecarPath)) File.Delete(sidecarPath);
                    File.Move(_tempPath, sidecarPath);
                    return new FileInfo(sidecarPath).Length;
                }
                catch (Exception e)
                {
                    _error = _error ?? (e.GetType().Name + ": " + e.Message);
                    try { File.Delete(_tempPath); } catch (Exception) { }
                    return -1;
                }
            }
        }

        #endregion

        #region 읽기 (재생 중)

        /// <summary>
        /// 재생 중 읽기 — 파일을 통째로 메모리에 올리고(30분 판 약 3MB) 항목 목록을 만든다.
        /// <see cref="Build"/> 는 기준본부터 변화분을 차례로 적용해 그 항목의 전체 한 장을 만든다 (앞으로 가면 이어서, 뒤로 가면 처음부터).
        /// </summary>
        public sealed class Reader
        {
            public struct Entry { public int Tick; public int RawLen; public int Offset; public int GzLen; }

            private readonly byte[] _file;
            private readonly int _start;
            public readonly List<Entry> Entries = new List<Entry>();
            /// <summary>블록 형식 — <see cref="FORMAT_MATCH_STATS"/> 미만이면 한 장에 판 기록 구간이 없다.</summary>
            public int Format { get; private set; }
            public bool HasMatchStats => Format >= FORMAT_MATCH_STATS;
            public long RecordedAt { get; private set; }
            public int Seed { get; private set; }
            public int IntervalTicks { get; private set; }

            private readonly SnapshotDelta _codec = new SnapshotDelta();
            private readonly MemoryStream _full = new MemoryStream(4 << 20);
            private readonly List<SnapshotDelta.Seg> _segs = new List<SnapshotDelta.Seg>(4096);
            private byte[] _raw = Array.Empty<byte>();

            /// <summary>마지막으로 조립한 장의 구간 목록 (복원 때 읽기 어긋남 진단용).</summary>
            public List<SnapshotDelta.Seg> Segments => _segs;

            /// <summary>마지막으로 조립한 장 (항목 번호 · 바이트) — 이어 녹화가 다음 변화분의 기준으로 쓴다.</summary>
            public int BuiltIndex => _builtIndex;
            public byte[] BuiltBuffer => _codec.PrevBuffer;
            public int BuiltLength => _codec.PrevLength;

            /// <summary>항목의 압축 바이트 사본.</summary>
            public byte[] CompressedBytes(int index)
            {
                var e = Entries[index];
                var b = new byte[e.GzLen];
                Buffer.BlockCopy(_file, e.Offset, b, 0, e.GzLen);
                return b;
            }
            private int _builtIndex = -1;

            private Reader(byte[] file, int start) { _file = file; _start = start; }

            /// <summary>
            /// 리플레이의 구간 정보 열기 — 리플레이 끝에 붙은 블록, 없으면 시험 때 만든 별도 파일(.sywsnap).
            /// 실패하면 null 과 이유. 끝이 잘린 항목은 버리고 앞부분만 쓴다.
            /// </summary>
            public static Reader OpenForReplay(string replayPath, out string error)
            {
                error = null;
                try
                {
                    if (string.IsNullOrEmpty(replayPath) || !File.Exists(replayPath)) { error = "리플레이 파일 없음"; return null; }
                    byte[] file = File.ReadAllBytes(replayPath);
                    long off = FindBlock(file);
                    if (off > 0) return Parse(file, (int)off, file.Length - FooterSize, out error);
                    string side = PathFor(replayPath);
                    if (File.Exists(side)) { var sf = File.ReadAllBytes(side); return Parse(sf, 0, sf.Length, out error); }
                    error = "구간 정보 없음 (이 기능 이전 녹화)";
                    return null;
                }
                catch (Exception e)
                {
                    error = e.GetType().Name + ": " + e.Message;
                    return null;
                }
            }

            private static Reader Parse(byte[] file, int start, int end, out string error)
            {
                error = null;
                try
                {
                    var r = new Reader(file, start);
                    var br = new BinaryReader(new MemoryStream(r._file, start, end - start, false));
                    var magic = br.ReadBytes(Magic.Length);
                    for (int i = 0; i < Magic.Length; i++)
                        if (magic.Length != Magic.Length || magic[i] != Magic[i]) { error = "구간 정보 파일 아님"; return null; }
                    int fmt = br.ReadInt32();
                    if (fmt < MIN_READ_FORMAT || fmt > FORMAT) { error = $"형식 {fmt} (지원 {MIN_READ_FORMAT}~{FORMAT})"; return null; }
                    r.Format = fmt;
                    r.RecordedAt = br.ReadInt64();
                    r.Seed = br.ReadInt32();
                    r.IntervalTicks = br.ReadInt32();
                    long len = end - start;
                    while (br.BaseStream.Position + 12 <= len)
                    {
                        int tick = br.ReadInt32(), raw = br.ReadInt32(), gz = br.ReadInt32();
                        int off = (int)br.BaseStream.Position;
                        if (gz < 0 || off + (long)gz > len) break;
                        r.Entries.Add(new Entry { Tick = tick, RawLen = raw, Offset = start + off, GzLen = gz });
                        br.BaseStream.Position = off + gz;
                    }
                    if (r.Entries.Count == 0) { error = "항목 없음"; return null; }
                    return r;
                }
                catch (Exception e)
                {
                    error = e.GetType().Name + ": " + e.Message;
                    return null;
                }
            }

            /// <summary>목표 틱으로 가려면 쓸 항목 — 복원 후 다음 틱(스냅샷 틱 + 1)이 목표 이하인 마지막 항목. 없으면 -1.</summary>
            public int IndexFor(int targetTick)
            {
                int best = -1;
                for (int i = 0; i < Entries.Count; i++)
                    if (Entries[i].Tick + 1 <= targetTick) best = i; else break;
                return best;
            }

            /// <summary>
            /// 항목 <paramref name="index"/> 의 전체 한 장을 만든다. 반환 버퍼는 다음 Build 전까지 유효 (<paramref name="len"/> 바이트).
            /// 실패하면 null 과 이유.
            /// </summary>
            public byte[] Build(int index, out int len, out string error)
            {
                len = 0;
                error = null;
                if (index < 0 || index >= Entries.Count) { error = $"항목 {index} 없음"; return null; }
                if (index < _builtIndex || _builtIndex < 0) { _codec.Clear(); _builtIndex = -1; }
                try
                {
                    for (int i = _builtIndex + 1; i <= index; i++)
                    {
                        var e = Entries[i];
                        if (_raw.Length < e.RawLen) _raw = new byte[e.RawLen + e.RawLen / 4];
                        using (var gz = new GZipStream(new MemoryStream(_file, e.Offset, e.GzLen, false), CompressionMode.Decompress))
                        {
                            int got = 0;
                            while (got < e.RawLen)
                            {
                                int n = gz.Read(_raw, got, e.RawLen - got);
                                if (n <= 0) break;
                                got += n;
                            }
                            if (got != e.RawLen) throw new InvalidDataException($"T{e.Tick} 압축 풀기 길이 {got}/{e.RawLen}");
                        }
                        string err = _codec.Decode(_raw, e.RawLen, _full, _segs);
                        if (err != null) throw new InvalidDataException($"T{e.Tick} 변화분 적용 실패 — {err}");
                        _codec.SetPrev(_full.GetBuffer(), (int)_full.Length, _segs);
                        _builtIndex = i;
                    }
                    len = _codec.PrevLength;
                    return _codec.PrevBuffer;
                }
                catch (Exception ex)
                {
                    _codec.Clear();
                    _builtIndex = -1;
                    error = ex.Message;
                    return null;
                }
            }
        }

        #endregion
    }
}
