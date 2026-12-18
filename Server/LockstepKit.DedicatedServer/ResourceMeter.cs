using System;
using System.Diagnostics;
using LockstepKit.Protocol.Transport;

namespace LockstepKit.DedicatedServer
{
    /// <summary>
    /// [H3-DSd 11-25] 용량 산정용 서버 자원 계측 — 상태 줄(10초마다)과 종료 때 합계.
    ///
    /// <code>
    /// [Server] 자원 game=1 conn=2 in=3.1KB/s out=3.4KB/s pin=41/s pout=45/s mem=12.3MB(작업 34.1MB) cpu=0.8%
    /// [Server] 자원 합계 게임 612s · 받음 1840KB · 보냄 2010KB · 게임 중 평균 in=3.0KB/s out=3.3KB/s · 최대 접속 2 · 최대 메모리 12.9MB · CPU 평균 0.7%(게임 중)
    /// </code>
    ///
    /// <para>트래픽 = LiteNetLib 통계(전송 계층 헤더 포함 UDP 페이로드, IP/UDP 헤더 28바이트는 빠짐). CPU = 코어 1개 기준 %.
    /// 메모리 = 전용(private) 바이트 — 같은 장비 서버끼리 나눠 쓰는 .NET 런타임 분은 작업 집합에만 있다.</para>
    /// <para>계측은 출력 전용이라 판에 영향이 없다(서버는 게임을 계산하지 않는다).</para>
    /// </summary>
    internal sealed class ResourceMeter
    {
        private readonly LiteNetLibTransport _transport;
        private readonly Process _proc = Process.GetCurrentProcess();
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        private long _lastIn, _lastOut, _lastPin, _lastPout;
        private TimeSpan _lastCpu;
        private double _lastSec;

        // 합계 — 게임 중 구간만 따로 센다(로비 대기는 거의 0이라 평균을 흐린다)
        private double _gameSec;
        private long _gameIn, _gameOut;
        private double _gameCpuSec;
        private long _peakPrivate;
        private int _peakConn;

        public ResourceMeter(LiteNetLibTransport transport)
        {
            _transport = transport;
            _lastCpu = SafeCpu();
        }

        /// <summary>지난 표본 이후 구간의 값 한 줄. <paramref name="inGame"/> 이면 합계의 '게임 중' 구간에 더한다.</summary>
        public string Sample(bool inGame, int connected)
        {
            double now = _clock.Elapsed.TotalSeconds;
            double dt = Math.Max(0.001, now - _lastSec);
            _transport.TryGetTraffic(out long bin, out long bout, out long pin, out long pout, out long loss);
            TimeSpan cpu = SafeCpu();

            long dIn = bin - _lastIn, dOut = bout - _lastOut, dPin = pin - _lastPin, dPout = pout - _lastPout;
            double cpuPct = (cpu - _lastCpu).TotalSeconds / dt * 100.0;

            _proc.Refresh();
            long priv = _proc.PrivateMemorySize64;
            long ws = _proc.WorkingSet64;
            if (priv > _peakPrivate) _peakPrivate = priv;
            if (connected > _peakConn) _peakConn = connected;

            if (inGame)
            {
                _gameSec += dt;
                _gameIn += dIn;
                _gameOut += dOut;
                _gameCpuSec += (cpu - _lastCpu).TotalSeconds;
            }

            _lastIn = bin; _lastOut = bout; _lastPin = pin; _lastPout = pout; _lastCpu = cpu; _lastSec = now;

            // 관리 힙 — 전용 메모리가 느는 게 '살아 있는 객체'(누수)인지 '수거기가 잡아 둔 여유분'인지 가른다(11-25)
            var gi = GC.GetGCMemoryInfo();
            _transport.GetReliableBacklog(out int backlog, out int worstBacklog);
            return $"game={(inGame ? 1 : 0)} conn={connected} in={dIn / dt / 1024.0:0.0}KB/s out={dOut / dt / 1024.0:0.0}KB/s " +
                   $"pin={dPin / dt:0}/s pout={dPout / dt:0}/s loss={loss} mem={priv / 1048576.0:0.0}MB(작업 {ws / 1048576.0:0.0}MB) cpu={cpuPct:0.0}% " +
                   $"heap={GC.GetTotalMemory(false) / 1048576.0:0.0}MB(수거 후 {gi.HeapSizeBytes / 1048576.0:0.0} · 조각 {gi.FragmentedBytes / 1048576.0:0.0}) " +
                   $"gc={GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)} " +
                   $"backlog={backlog}(최대 접속 {worstBacklog})";
        }

        /// <summary>종료 때 한 줄 — 게임 중 구간 평균 · 최대 메모리 · 최대 접속.</summary>
        public string Summary()
        {
            _transport.TryGetTraffic(out long bin, out long bout, out _, out _, out long loss);
            double g = Math.Max(0.001, _gameSec);
            return $"게임 {_gameSec:0}s · 받음 {bin / 1024}KB · 보냄 {bout / 1024}KB · 게임 중 평균 in={_gameIn / g / 1024.0:0.0}KB/s out={_gameOut / g / 1024.0:0.0}KB/s · " +
                   $"최대 접속 {_peakConn} · 최대 메모리 {_peakPrivate / 1048576.0:0.0}MB · CPU 평균 {_gameCpuSec / g * 100.0:0.0}%(게임 중) · 손실 {loss}";
        }

        private TimeSpan SafeCpu()
        {
            try { _proc.Refresh(); return _proc.TotalProcessorTime; }
            catch (Exception) { return TimeSpan.Zero; }
        }
    }
}
