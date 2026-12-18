using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using LockstepKit.Core;
using LiteNetLib;
using LiteNetLib.Utils;

namespace LockstepKit.Protocol.Transport
{
    /// <summary>
    /// LiteNetLib 전송 구현 — <b>내부 개발·에디터 경로</b>.
    ///
    /// <para>여기 있던 코드는 원래 <c>NetworkManager</c> 안에 있었다(2026-09-12 분리).
    /// 동작은 그대로 옮겼고, 상위가 쓰던 공개 API 시그니처도 바뀌지 않았다.</para>
    ///
    /// <para>⚠️ MonoBehaviour 가 아니다 — 순수 C# 이다. 상위가 <see cref="Poll"/> 을 매 프레임 부른다.</para>
    /// </summary>
    public sealed class LiteNetLibTransport : ITransport, IPeerControl, INetEventListener
    {
        private readonly TransportConfig _config;
        private readonly NetDataWriter _dataWriter = new NetDataWriter();

        private NetManager _netManager;

        /// <summary>피어 열거용 재사용 버퍼 — 매 프레임 불릴 수 있어 할당을 만들지 않는다.</summary>
        private readonly List<NetPeer> _peerCache = new List<NetPeer>(8);

        /// <summary>
        /// 소켓 수신 검증 플래그 — <c>SendUnconnectedMessage</c> 로 자기 자신에게 PING 후 수신 확인.
        /// 바인딩만 성공하고 <b>수신이 안 되는</b> 상태를 걸러낸다.
        /// </summary>
        private bool _socketVerified;

        public LiteNetLibTransport(TransportConfig config)
        {
            _config = config ?? new TransportConfig();
            NetDebug.Logger = new ProtocolNetLogger();
        }

        public bool IsRunning => _netManager?.IsRunning ?? false;
        public int ConnectedPeersCount => _netManager?.ConnectedPeersCount ?? 0;

        public event Action<int> PeerConnected;
        public event Action<int, string> PeerDisconnected;
        public event Action<int, NetDataReader> DataReceived;

        // ──────────────────────────────────────────────────────────────
        // 수명
        // ──────────────────────────────────────────────────────────────

        public bool StartServer(int port)
        {
            if (_netManager != null && _netManager.IsRunning)
            {
                KitLog.Warning(LogCategory.Transport, "[Transport] 이미 실행 중");
                return false;
            }

            // 이전 NetManager 강제 정리 (Stop 후 Running=false 로 남은 경우)
            if (_netManager != null)
            {
                KitLog.Warning(LogCategory.Transport, "[Transport] StartServer: 이전 NetManager 잔존 → 강제 정리");
                _netManager.Stop(true);
                _netManager = null;
            }

            // 바인딩만 보고 성공으로 치면 안 된다 — 수신이 막힌 소켓이 실제로 나온다.
            const int maxRetries = 3;
            for (int attempt = 1; attempt <= maxRetries; attempt++)
            {
                if (attempt > 1)
                {
                    Thread.Sleep(200);   // 재시도 전 OS 소켓 해제 대기
                    KitLog.Warning(LogCategory.Transport, $"[Transport] 서버 시작 재시도 ({attempt}/{maxRetries})");
                }

                _netManager = CreateManager(unconnectedMessages: true);

                if (!_netManager.Start(port))
                {
                    KitLog.Error(LogCategory.Transport, $"[Transport] 서버 바인딩 실패 - Port: {port}, attempt:{attempt}");
                    _netManager = null;
                    continue;
                }

                if (VerifySocket(port))
                {
                    // 연결 없는 패킷은 위 소켓 확인 핑에만 쓴다 → 확인이 끝나면 끈다(보안 요구서 §5 #6, 11-25).
                    //   켜 둔 채면 누구나 보낸 연결 없는 패킷을 받아 처리한다(응답은 안 해 증폭 통로는 아니지만 처리 부담).
                    _netManager.UnconnectedMessagesEnabled = false;
                    KitLog.Info(LogCategory.Transport, $"[Transport] 서버 시작 성공 - Port: {port}, attempt:{attempt}");
                    return true;
                }

                KitLog.Warning(LogCategory.Transport, $"[Transport] 소켓 수신 검증 실패 - attempt:{attempt}, Stop 후 재시도");
                _netManager.Stop(true);
                _netManager = null;
            }

            KitLog.Error(LogCategory.Transport, $"[Transport] 서버 시작 실패 (소켓 수신 불가) - Port: {port}, {maxRetries}회 시도");
            return false;
        }

        /// <summary>자기 자신에게 PING 을 쏘고 돌아오는지 본다 (최대 500ms).</summary>
        private bool VerifySocket(int port)
        {
            _socketVerified = false;

            var writer = new NetDataWriter();
            writer.Put("PING_TEST");
            _netManager.SendUnconnectedMessage(writer, new IPEndPoint(IPAddress.Loopback, port));

            for (int i = 0; i < 10; i++)
            {
                Thread.Sleep(50);
                _netManager.PollEvents();
                if (_socketVerified) return true;
            }
            return false;
        }

        public bool Connect(string address, int port)
        {
            if (_netManager != null && _netManager.IsRunning)
            {
                KitLog.Warning(LogCategory.Transport, "[Transport] 이미 연결 중");
                return false;
            }

            if (_netManager != null)
            {
                KitLog.Warning(LogCategory.Transport, "[Transport] Connect: 이전 NetManager 잔존 → 강제 정리");
                _netManager.Stop(true);
                _netManager = null;
                Thread.Sleep(50);
            }

            _netManager = CreateManager(unconnectedMessages: false);

            // 클라이언트는 로컬 포트 0 으로 시작 (OS 자동 할당)
            if (!_netManager.Start())
            {
                KitLog.Error(LogCategory.Transport, "[Transport] 클라이언트 NetManager 시작 실패");
                _netManager = null;
                return false;
            }

            // IP 면 직접 파싱한다 — DNS 해석을 건너뛰어 접속이 빨라진다.
            if (IPAddress.TryParse(address, out IPAddress ipAddress))
                _netManager.Connect(new IPEndPoint(ipAddress, port), _config.ConnectionKey);
            else
                _netManager.Connect(address, port, _config.ConnectionKey);

            KitLog.Info(LogCategory.Transport, $"[Transport] 연결 시도 - {address}:{port}");
            return true;
        }

        /// <summary>
        /// 트래픽 통계를 켠다 — <b>Start 전에</b> 정한다. 데디 서버가 상태 줄 · 용량 산정에 쓴다(11-25). 기본 꺼짐(P2P 호스트 · 클라는 안 쓴다).
        /// </summary>
        public bool EnableTrafficStats { get; set; }

        /// <summary>시작 이후 누적 트래픽(전송 계층 헤더 포함 UDP 페이로드). 통계가 꺼져 있거나 시작 전이면 거짓.</summary>
        public bool TryGetTraffic(out long bytesIn, out long bytesOut, out long packetsIn, out long packetsOut, out long packetLoss)
        {
            var nm = _netManager;
            if (!EnableTrafficStats || nm == null)
            {
                bytesIn = bytesOut = packetsIn = packetsOut = packetLoss = 0;
                return false;
            }
            var s = nm.Statistics;
            bytesIn = s.BytesReceived;
            bytesOut = s.BytesSent;
            packetsIn = s.PacketsReceived;
            packetsOut = s.PacketsSent;
            packetLoss = s.PacketLoss;
            return true;
        }

        /// <summary>
        /// 모든 접속의 '아직 확인 응답을 못 받아 붙들고 있는' 신뢰 순서 패킷 수 합과 가장 많은 한 접속의 값.
        /// 받는 쪽이 못 따라오면 이 값이 끝없이 커지고 메모리가 함께 는다(11-25 부하 시험). 서버 상태 줄 진단용.
        /// </summary>
        public void GetReliableBacklog(out int total, out int worst)
        {
            total = worst = 0;
            var nm = _netManager;
            if (nm == null) return;
            foreach (var p in nm.ConnectedPeerList)
            {
                int n = p.GetPacketsCountInReliableQueue(0, true);
                total += n;
                if (n > worst) worst = n;
            }
        }

        private NetManager CreateManager(bool unconnectedMessages)
        {
            return new NetManager(this)
            {
                UpdateTime = _config.UpdateTimeMs,
                AutoRecycle = true,
                UnconnectedMessagesEnabled = unconnectedMessages,
                EnableStatistics = EnableTrafficStats,

                // 🔑 이탈 판정 — Steam 어댑터도 반드시 같은 값이어야 한다(§2.2).
                DisconnectTimeout = _config.DisconnectTimeoutMs,
                ReconnectDelay = _config.ReconnectDelayMs,
                MaxConnectAttempts = _config.MaxConnectAttempts,
            };
        }

        public void Stop(bool disconnectPeers)
        {
            if (_netManager == null) return;

            // PollEvents 를 먼저 차단한다 — 정리 중에 이벤트가 올라오면 상위 상태가 꼬인다.
            var nm = _netManager;
            _netManager = null;

            if (disconnectPeers) nm.DisconnectAll();
            nm.Stop(true);   // force=true 로 소켓 즉시 해제
        }

        /// <summary>
        /// 메인 스레드를 막지 않고 소켓을 정리한다 (앱 종료 경로 전용).
        ///
        /// <para>🔑 <c>NetManager.Stop()</c> 은 내부에서 <c>_logicThread.Join()</c> 을
        /// <b>타임아웃 없이</b> 부른다 — 로직 스레드가 소켓 작업에 걸리면 메인 스레드도 같이 멈춘다.
        /// 별도 스레드로 밀어내고 500ms 만 기다린다(초과분은 프로세스 종료가 처리).</para>
        /// </summary>
        public void StopAsyncForQuit(int joinMs = 500)
        {
            if (_netManager == null) return;

            var nm = _netManager;
            _netManager = null;

            var stopThread = new Thread(() =>
            {
                try { nm.DisconnectAll(); } catch (Exception) { }
                try { nm.Stop(true); } catch (Exception) { }
            });
            stopThread.IsBackground = true;
            stopThread.Start();
            stopThread.Join(joinMs);
        }

        public void Poll() => _netManager?.PollEvents();

        // ──────────────────────────────────────────────────────────────
        // 송신
        // ──────────────────────────────────────────────────────────────

        public NetDataWriter GetWriter()
        {
            _dataWriter.Reset();
            return _dataWriter;
        }

        public void SendTo(int peerId, NetDataWriter writer, DeliveryMethod deliveryMethod)
        {
            if (_netManager == null) return;
            _netManager.GetPeerById(peerId)?.Send(writer, deliveryMethod);
        }

        public void SendToAll(NetDataWriter writer, DeliveryMethod deliveryMethod)
        {
            if (_netManager == null) return;
            _netManager.SendToAll(writer, deliveryMethod);
        }

        public void SendToAllExcept(NetDataWriter writer, int excludePeerId, DeliveryMethod deliveryMethod)
        {
            if (_netManager == null) return;
            var excludePeer = _netManager.GetPeerById(excludePeerId);
            _netManager.SendToAll(writer, deliveryMethod, excludePeer);
        }

        public void SendToFirstPeer(NetDataWriter writer, DeliveryMethod deliveryMethod)
        {
            if (_netManager == null) return;
            _netManager.FirstPeer?.Send(writer, deliveryMethod);
        }

        // ──────────────────────────────────────────────────────────────
        // IPeerControl — 데디 서버 접속 정리 (H3-DSb)
        // ──────────────────────────────────────────────────────────────

        public void DisconnectPeer(int peerId)
        {
            if (_netManager == null) return;
            var peer = _netManager.GetPeerById(peerId);
            if (peer != null) _netManager.DisconnectPeer(peer);
        }

        public string GetPeerAddress(int peerId)
        {
            var peer = _netManager?.GetPeerById(peerId);
            return peer?.Address?.ToString() ?? "";
        }

        public int GetReliableBacklog(int peerId)
        {
            var peer = _netManager?.GetPeerById(peerId);
            return peer != null ? peer.GetPacketsCountInReliableQueue(0, true) : 0;
        }

        // ──────────────────────────────────────────────────────────────
        // 진단
        // ──────────────────────────────────────────────────────────────

        /// <summary>
        /// 연결된 피어의 RTT 를 채운다.
        ///
        /// <para>🔑 <c>NetPeer.Ping</c> 이 아니라 <c>RoundTripTime</c> 을 쓴다 —
        /// LiteNetLib 의 <c>Ping</c> 은 <b>편도(RTT/2)</b> 라, 스팀의 <c>m_nPing</c>(왕복)과
        /// 그대로 비교하면 <b>두 배 차이가 나는 것처럼 보인다.</b></para>
        /// </summary>
        public void CollectPeerLinks(List<PeerLinkInfo> buffer)
        {
            buffer.Clear();
            if (_netManager == null) return;

            _peerCache.Clear();
            _netManager.GetPeersNonAlloc(_peerCache, ConnectionState.Connected);

            for (int i = 0; i < _peerCache.Count; i++)
            {
                var peer = _peerCache[i];
                buffer.Add(new PeerLinkInfo
                {
                    PeerId = peer.Id,
                    PingMs = peer.RoundTripTime,
                    IsRelayed = false,                      // IP 직결뿐이다
                    Route = $"직결(IP) {peer.Address}",
                });
            }
        }

        // ──────────────────────────────────────────────────────────────
        // INetEventListener — 여기서는 전달만 한다. 판단은 상위가 한다.
        // ──────────────────────────────────────────────────────────────

        public void OnPeerConnected(NetPeer peer)
        {
            KitLog.Info(LogCategory.Transport, $"[Transport] 피어 연결됨 - ID: {peer.Id}, Address: {peer.Address}:{peer.Port}");
            PeerConnected?.Invoke(peer.Id);
        }

        public void OnPeerDisconnected(NetPeer peer, DisconnectInfo disconnectInfo)
        {
            string reason = disconnectInfo.Reason.ToString();
            KitLog.Info(LogCategory.Transport, $"[Transport] 피어 연결 해제 - ID: {peer.Id}, Reason: {reason}");
            PeerDisconnected?.Invoke(peer.Id, reason);
        }

        public void OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channelNumber, DeliveryMethod deliveryMethod)
        {
            DataReceived?.Invoke(peer.Id, reader);
        }

        public void OnNetworkReceiveUnconnected(IPEndPoint remoteEndPoint, NetPacketReader reader, UnconnectedMessageType messageType)
        {
            // 위 VerifySocket 이 쏜 PING 이 돌아온 것. 내용은 보지 않는다 — 수신 자체가 증거다.
            _socketVerified = true;
        }

        public void OnNetworkError(IPEndPoint endPoint, SocketError socketError)
        {
            KitLog.Error(LogCategory.Transport, $"[Transport] 네트워크 오류 - EP: {endPoint}, Error: {socketError}");
        }

        public void OnNetworkLatencyUpdate(NetPeer peer, int latency)
        {
            // 지연 시간 업데이트 — 현재 소비처 없음
        }

        public void OnConnectionRequest(ConnectionRequest request)
        {
            if (_netManager != null && _netManager.ConnectedPeersCount < _config.MaxConnections)
            {
                request.AcceptIfKey(_config.ConnectionKey);
            }
            else
            {
                request.Reject();
                KitLog.Warning(LogCategory.Transport, "[Transport] 연결 요청 거부 (최대 인원)");
            }
        }

        // ──────────────────────────────────────────────────────────────

        /// <summary>LiteNetLib 로그를 공용 로그 출구로 넘긴다 (Unity 에선 콘솔, 서버에선 서버 출력 — <see cref="ProtocolLog"/>).</summary>
        private class ProtocolNetLogger : INetLogger
        {
            public void WriteNet(NetLogLevel level, string str, params object[] args)
            {
                string message = args.Length > 0 ? string.Format(str, args) : str;
                switch (level)
                {
                    case NetLogLevel.Warning: KitLog.Warning(LogCategory.Transport, $"[LiteNetLib] {message}"); break;
                    case NetLogLevel.Error:   KitLog.Error(LogCategory.Transport, $"[LiteNetLib] {message}"); break;
                    default:                  KitLog.Info(LogCategory.Transport, $"[LiteNetLib] {message}"); break;
                }
            }
        }
    }
}
