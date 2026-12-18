using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using UnityEngine;
using LiteNetLib;
using LiteNetLib.Utils;
using Steamworks;

namespace LockstepKit.Optional.Steam
{
    /// <summary>
    /// Steam 전송 구현 (SDR) — <b>스팀 배포 빌드 경로</b>.
    ///
    /// <para>── 왜 필요한가 ────────────────────────────────────────────────
    /// 현재 접속은 IP 직접 입력이라 <b>NAT 통과 수단이 전혀 없다.</b> 같은 LAN 이 아니면
    /// 호스트가 포트포워딩을 해야 하고, 양쪽이 공유기 뒤면 그마저도 안 된다.
    /// SDR 은 홀펀칭을 시도하고 <b>실패하면 밸브 릴레이로 넘어간다</b> —
    /// 홀펀칭만으로는 못 뚫는 조합(Symmetric NAT 등)이 실제로 있어서 이 폴백이 핵심이다.
    /// 덤으로 SteamID 로만 통신하므로 <b>상대에게 IP 가 노출되지 않는다.</b></para>
    ///
    /// <para>── 구현 메모 ──────────────────────────────────────────────────
    /// <c>ISteamNetworkingSockets</c>(연결 기반)를 쓴다. <c>ISteamNetworkingMessages</c>(연결리스)도
    /// 있지만 우리 모델이 peer 기반이라 이쪽이 1:1 로 맞고, 연결·해제 이벤트가 명확하다.</para>
    ///
    /// <para>🔑 <b>콜백 펌프는 우리가 돌리지 않는다.</b> <c>SteamAPI.RunCallbacks()</c> 는
    /// <c>lk_SteamManager</c> 가 매 프레임 부른다. 여기 <see cref="Poll"/> 은 메시지 수신만 한다.</para>
    ///
    /// <para>⚠️ <b>미검증 코드다 (2026-09-12).</b> 한 PC·한 스팀 계정으로는 같은 App ID 인스턴스를
    /// 2개 띄울 수 없어 이 경로를 테스트할 수 없다. 그래서 내부 빌드 기본값은 여전히 LiteNetLib 이고,
    /// 이쪽은 외부 배포 채널이거나 <c>-steamnet</c> 을 줬을 때만 쓰인다
    /// (<c>lk_NetworkManager.ResolveTransportMode</c>). 계정·PC 2대가 준비되면 그때 검증한다.</para>
    /// </summary>
    public sealed class lk_SteamTransport : Ilk_Transport
    {
        /// <summary>한 번에 꺼내올 수신 메시지 수. 틱당 메시지가 이보다 많으면 다음 Poll 로 넘어간다.</summary>
        private const int MAX_RECEIVE_PER_POLL = 64;

        /// <summary>
        /// 개인 계정 SteamID64 의 최소값 (<c>0x0110000100000000</c>).
        /// 주소 문자열이 SteamID 인지 IP 인지 가르는 데 쓴다 — <see cref="LooksLikeSteamId"/>.
        /// </summary>
        public const ulong STEAMID64_INDIVIDUAL_BASE = 76561197960265728UL;

        private readonly lk_TransportConfig _config;
        private readonly NetDataWriter _dataWriter = new NetDataWriter();
        private readonly NetDataReader _reader = new NetDataReader();

        // 수신 버퍼 — 매 메시지 new byte[] 를 피한다(틱당 수십 건).
        private byte[] _recvBuffer = new byte[8192];
        private readonly IntPtr[] _msgPtrs = new IntPtr[MAX_RECEIVE_PER_POLL];

        private HSteamListenSocket _listenSocket = HSteamListenSocket.Invalid;
        private HSteamNetPollGroup _pollGroup = HSteamNetPollGroup.Invalid;

        // peerId ↔ 연결 핸들. peerId 는 라우팅 토큰일 뿐이라 sim 에 들어가지 않는다(§2.2).
        //   LiteNetLib 의 peer.Id 와 같은 성격으로, 호스트 기준 연결 순서대로 매긴다.
        private readonly Dictionary<int, HSteamNetConnection> _peerToConn = new Dictionary<int, HSteamNetConnection>(8);
        private readonly Dictionary<HSteamNetConnection, int> _connToPeer = new Dictionary<HSteamNetConnection, int>(8);

        /// <summary>
        /// <b>수립 완료된</b> 피어만 담는다.
        ///
        /// 🔑 <c>_peerToConn</c> 과 따로 두는 이유 — 클라이언트는 <see cref="Connect"/> 직후부터
        /// 핸들을 갖지만 아직 연결된 게 아니다. 이걸 세면
        /// <c>lk_NetworkManager.IsConnecting</c>(<c>ConnectedPeersCount == 0</c> 으로 판단)이
        /// <b>곧바로 거짓</b>이 되어 "연결 중" 상태가 통째로 사라진다.
        /// </summary>
        private readonly HashSet<int> _established = new HashSet<int>();

        private readonly List<int> _peerIdCache = new List<int>(8);   // 순회 중 수정 대비 + GC 회피

        private int _nextPeerId;
        private bool _isServer;
        private bool _running;
        private int _virtualPort;

        private Callback<SteamNetConnectionStatusChangedCallback_t> _statusCallback;

        public lk_SteamTransport(lk_TransportConfig config)
        {
            _config = config ?? new lk_TransportConfig();
        }

        public bool IsRunning => _running;
        public int ConnectedPeersCount => _established.Count;

        public event Action<int> PeerConnected;
        public event Action<int, string> PeerDisconnected;
        public event Action<int, NetDataReader> DataReceived;

        /// <summary>
        /// 주소 문자열이 SteamID64 인가 (IP·호스트명과 구분).
        ///
        /// <para>🔑 IPv4 는 점, IPv6 는 콜론이 들어가 <c>ulong</c> 로 파싱되지 않는다.
        /// 그래서 "순수 숫자 + 개인계정 범위" 만 통과시키면 오판이 없다.
        /// 이 판정이 <b>내부 IP 테스트와 스팀 배포를 같은 입력 칸으로 공존</b>시킨다.</para>
        /// </summary>
        public static bool LooksLikeSteamId(string address)
        {
            return !string.IsNullOrEmpty(address)
                   && ulong.TryParse(address, out ulong id)
                   && id >= STEAMID64_INDIVIDUAL_BASE;
        }

        /// <summary>내 SteamID64 문자열 — 호스트가 상대에게 알려줄 "주소".</summary>
        public static string GetLocalSteamIdString()
        {
            return LockstepKit.Network.Steam.lk_SteamManager.IsInitialized
                ? SteamUser.GetSteamID().m_SteamID.ToString()
                : string.Empty;
        }

        // ──────────────────────────────────────────────────────────────
        // 수명
        // ──────────────────────────────────────────────────────────────

        public bool StartServer(int port)
        {
            if (_running)
            {
                Debug.LogWarning("[SteamTransport] 이미 실행 중");
                return false;
            }

            if (!EnsureSteamReady()) return false;

            _isServer = true;
            _virtualPort = port;
            _nextPeerId = 1;   // 0 은 "서버" 자리 예약 (SendToFirstPeer)
            ApplyTimeoutConfig();
            Subscribe();

            _pollGroup = SteamNetworkingSockets.CreatePollGroup();

            _listenSocket = SteamNetworkingSockets.CreateListenSocketP2P(_virtualPort, 0, null);
            if (_listenSocket == HSteamListenSocket.Invalid)
            {
                Debug.LogError("[SteamTransport] 리슨 소켓 생성 실패");
                Cleanup();
                return false;
            }

            _running = true;
            Debug.Log($"[SteamTransport] 호스트 시작 — vport:{_virtualPort}, SteamID:{GetLocalSteamIdString()}");
            return true;
        }

        /// <summary>
        /// 접속. <paramref name="address"/> 는 <b>SteamID64 문자열</b>이다.
        ///
        /// <para>🔑 인터페이스 시그니처를 바꾸지 않으려고 주소 칸을 그대로 쓴다 —
        /// LiteNetLib 은 IP, Steam 은 SteamID 를 담는 "주소 문자열" 로 일반화한 것이다.
        /// 덕분에 로비·접속 UI 호출부가 무수정이다.</para>
        ///
        /// <para>여기 IP 가 들어올 일은 사실상 없다 — 상위(<c>ResolveTransportMode</c>)가
        /// 주소 모양을 먼저 보고 IP 면 LiteNetLib 을 고르기 때문이다. 그래도 방어한다.</para>
        /// </summary>
        public bool Connect(string address, int port)
        {
            if (_running)
            {
                Debug.LogWarning("[SteamTransport] 이미 연결 중");
                return false;
            }

            if (!EnsureSteamReady()) return false;

            if (!LooksLikeSteamId(address))
            {
                Debug.LogError($"[SteamTransport] SteamID64 가 아니다: '{address}' — " +
                               "Steam 경로는 IP 로 접속할 수 없다(SDR 은 SteamID 로만 라우팅). " +
                               "IP 로 붙으려면 LiteNetLib 경로로 가야 한다.");
                return false;
            }

            ulong steamId64 = ulong.Parse(address);

            _isServer = false;
            _virtualPort = port;
            ApplyTimeoutConfig();
            Subscribe();

            _pollGroup = SteamNetworkingSockets.CreatePollGroup();

            var identity = new SteamNetworkingIdentity();
            identity.Clear();
            identity.SetSteamID(new CSteamID(steamId64));

            var conn = SteamNetworkingSockets.ConnectP2P(ref identity, _virtualPort, 0, null);
            if (conn == HSteamNetConnection.Invalid)
            {
                Debug.LogError($"[SteamTransport] 연결 시도 실패 — SteamID:{steamId64}");
                Cleanup();
                return false;
            }

            SteamNetworkingSockets.SetConnectionPollGroup(conn, _pollGroup);

            // 서버는 peer 0 으로 고정 — SendToFirstPeer 가 이걸 찾는다.
            // ⚠️ 아직 _established 에는 넣지 않는다 (연결 수립은 콜백에서).
            RegisterPeer(conn, 0);
            _nextPeerId = 1;
            _running = true;

            Debug.Log($"[SteamTransport] 연결 시도 — SteamID:{steamId64}, vport:{_virtualPort}");
            return true;
        }

        public void Stop(bool disconnectPeers)
        {
            if (!_running) return;

            _peerIdCache.Clear();
            foreach (var kvp in _peerToConn) _peerIdCache.Add(kvp.Key);

            for (int i = 0; i < _peerIdCache.Count; i++)
            {
                if (_peerToConn.TryGetValue(_peerIdCache[i], out var conn))
                {
                    // linger=false 로 즉시 끊는다. 취소 경로(disconnectPeers=false)는 사유도 남기지 않는다.
                    SteamNetworkingSockets.CloseConnection(conn, 0, disconnectPeers ? "shutdown" : null, false);
                }
            }

            Cleanup();
        }

        private void Cleanup()
        {
            if (_pollGroup != HSteamNetPollGroup.Invalid)
            {
                SteamNetworkingSockets.DestroyPollGroup(_pollGroup);
                _pollGroup = HSteamNetPollGroup.Invalid;
            }

            if (_listenSocket != HSteamListenSocket.Invalid)
            {
                SteamNetworkingSockets.CloseListenSocket(_listenSocket);
                _listenSocket = HSteamListenSocket.Invalid;
            }

            _peerToConn.Clear();
            _connToPeer.Clear();
            _established.Clear();
            _nextPeerId = 0;
            _running = false;

            Unsubscribe();
        }

        // ──────────────────────────────────────────────────────────────
        // 수신
        // ──────────────────────────────────────────────────────────────

        public void Poll()
        {
            if (!_running || _pollGroup == HSteamNetPollGroup.Invalid) return;

            int count = SteamNetworkingSockets.ReceiveMessagesOnPollGroup(_pollGroup, _msgPtrs, MAX_RECEIVE_PER_POLL);
            for (int i = 0; i < count; i++)
            {
                IntPtr ptr = _msgPtrs[i];
                try
                {
                    var msg = SteamNetworkingMessage_t.FromIntPtr(ptr);

                    if (msg.m_cbSize > 0 && _connToPeer.TryGetValue(msg.m_conn, out int peerId))
                    {
                        if (_recvBuffer.Length < msg.m_cbSize)
                            _recvBuffer = new byte[Mathf.NextPowerOfTwo(msg.m_cbSize)];

                        Marshal.Copy(msg.m_pData, _recvBuffer, 0, msg.m_cbSize);

                        // 🔑 버퍼를 그대로 넘긴다 — 상위가 동기로 소비하므로 다음 메시지가 덮어쓰기 전에
                        //    처리가 끝난다. LiteNetLib 의 NetPacketReader 도 같은 계약이다.
                        _reader.SetSource(_recvBuffer, 0, msg.m_cbSize);
                        DataReceived?.Invoke(peerId, _reader);
                    }
                }
                catch (Exception e)
                {
                    Debug.LogError($"[SteamTransport] 수신 처리 실패 — {e.Message}");
                }
                finally
                {
                    // ⚠️ 반드시 해제한다. 빠뜨리면 네이티브 메모리가 계속 샌다.
                    SteamNetworkingMessage_t.Release(ptr);
                }
            }
        }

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
            if (!_running) return;
            if (_peerToConn.TryGetValue(peerId, out var conn)) SendRaw(conn, writer, deliveryMethod);
        }

        public void SendToAll(NetDataWriter writer, DeliveryMethod deliveryMethod)
        {
            if (!_running) return;
            foreach (var kvp in _peerToConn) SendRaw(kvp.Value, writer, deliveryMethod);
        }

        public void SendToAllExcept(NetDataWriter writer, int excludePeerId, DeliveryMethod deliveryMethod)
        {
            if (!_running) return;
            foreach (var kvp in _peerToConn)
            {
                if (kvp.Key == excludePeerId) continue;
                SendRaw(kvp.Value, writer, deliveryMethod);
            }
        }

        public void SendToFirstPeer(NetDataWriter writer, DeliveryMethod deliveryMethod)
        {
            if (!_running) return;
            if (_peerToConn.TryGetValue(0, out var conn)) SendRaw(conn, writer, deliveryMethod);
        }

        /// <summary>
        /// 🔑 <c>SendMessageToConnection</c> 은 <b>호출 중에 바이트를 복사</b>한다.
        /// 그래서 공유 writer 버퍼를 넘겨도 안전하다(<see cref="Ilk_Transport.GetWriter"/> 계약).
        /// </summary>
        private void SendRaw(HSteamNetConnection conn, NetDataWriter writer, DeliveryMethod deliveryMethod)
        {
            if (writer == null || writer.Length <= 0) return;

            var handle = GCHandle.Alloc(writer.Data, GCHandleType.Pinned);
            try
            {
                var result = SteamNetworkingSockets.SendMessageToConnection(
                    conn, handle.AddrOfPinnedObject(), (uint)writer.Length,
                    ToSendFlags(deliveryMethod), out long _);

                // NoConnection 은 끊긴 직후 흔하다 — 해제 처리는 상태 콜백이 한다.
                if (result != EResult.k_EResultOK && result != EResult.k_EResultNoConnection)
                    Debug.LogWarning($"[SteamTransport] 송신 실패 — {result}");
            }
            finally
            {
                handle.Free();
            }
        }

        /// <summary>
        /// LiteNetLib 의 전송 보장을 Steam 플래그로 옮긴다.
        ///
        /// <para>🔑 현재 프로젝트에서 <c>DeliveryMethod</c> 를 명시하는 호출부는 없다
        /// (전부 기본값 <c>ReliableOrdered</c>). 즉 실질적으로 Reliable 하나뿐이라
        /// 전송 보장 의미가 바뀌지 않는다.</para>
        /// </summary>
        private static int ToSendFlags(DeliveryMethod method)
        {
            switch (method)
            {
                case DeliveryMethod.Unreliable:
                case DeliveryMethod.Sequenced:
                    return Constants.k_nSteamNetworkingSend_Unreliable;
                default:
                    return Constants.k_nSteamNetworkingSend_Reliable;
            }
        }

        // ──────────────────────────────────────────────────────────────
        // 연결 상태 콜백
        // ──────────────────────────────────────────────────────────────

        private void Subscribe()
        {
            if (_statusCallback == null)
                _statusCallback = Callback<SteamNetConnectionStatusChangedCallback_t>.Create(OnConnectionStatusChanged);
        }

        private void Unsubscribe()
        {
            if (_statusCallback != null)
            {
                _statusCallback.Dispose();
                _statusCallback = null;
            }
        }

        private void OnConnectionStatusChanged(SteamNetConnectionStatusChangedCallback_t param)
        {
            var conn = param.m_hConn;
            var state = param.m_info.m_eState;

            switch (state)
            {
                // 누군가 우리 리슨 소켓에 붙으려 한다 (호스트 전용).
                case ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connecting:
                {
                    if (!_isServer) break;               // 클라의 아웃바운드 시도는 우리가 만든 것
                    if (_connToPeer.ContainsKey(conn)) break;

                    if (_peerToConn.Count >= _config.MaxConnections)
                    {
                        SteamNetworkingSockets.CloseConnection(conn, 0, "server full", false);
                        Debug.LogWarning("[SteamTransport] 연결 요청 거부 (최대 인원)");
                        break;
                    }

                    if (SteamNetworkingSockets.AcceptConnection(conn) != EResult.k_EResultOK)
                    {
                        Debug.LogWarning("[SteamTransport] AcceptConnection 실패");
                        SteamNetworkingSockets.CloseConnection(conn, 0, null, false);
                        break;
                    }

                    SteamNetworkingSockets.SetConnectionPollGroup(conn, _pollGroup);
                    RegisterPeer(conn, _nextPeerId++);
                    break;
                }

                case ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connected:
                {
                    if (_connToPeer.TryGetValue(conn, out int peerId) && _established.Add(peerId))
                    {
                        Debug.Log($"[SteamTransport] 피어 연결됨 — peerId:{peerId}, " +
                                  $"SteamID:{param.m_info.m_identityRemote.GetSteamID()}");
                        PeerConnected?.Invoke(peerId);
                    }
                    break;
                }

                case ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ClosedByPeer:
                case ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ProblemDetectedLocally:
                {
                    string reason = state == ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ClosedByPeer
                        ? "RemoteConnectionClose" : "ConnectionFailed";

                    if (_connToPeer.TryGetValue(conn, out int peerId))
                    {
                        _established.Remove(peerId);
                        UnregisterPeer(conn, peerId);

                        Debug.Log($"[SteamTransport] 피어 연결 해제 — peerId:{peerId}, Reason:{reason}");

                        // 🔑 수립된 적 없는 연결도 알린다 — 클라 입장에서 "접속 실패" 가 조용히 묻히면
                        //    로비가 영원히 '연결 중' 으로 남는다.
                        //    LiteNetLib 도 ConnectionFailed 로 OnPeerDisconnected 를 준다.
                        PeerDisconnected?.Invoke(peerId, reason);
                    }

                    // 핸들은 어떤 경우에도 닫아야 자원이 회수된다.
                    SteamNetworkingSockets.CloseConnection(conn, 0, null, false);
                    break;
                }
            }
        }

        // ──────────────────────────────────────────────────────────────
        // 진단
        // ──────────────────────────────────────────────────────────────

        /// <summary>
        /// 연결된 피어의 RTT 와 <b>릴레이 경유 여부</b>를 채운다.
        ///
        /// <para>🔑 릴레이 여부가 R-9 판단의 핵심이다 — SDR 은 홀펀칭에 실패하면
        /// 밸브 릴레이로 넘어가는데, 그때 RTT 가 크게 달라질 수 있다.
        /// 이 값이 없으면 "느린 게 경로 탓인지 SDR 탓인지" 를 가를 수 없다.
        /// <c>m_idPOPRelay</c> 는 <b>릴레이를 안 쓰면 0</b> 이다.</para>
        /// </summary>
        public void CollectPeerLinks(List<lk_PeerLinkInfo> buffer)
        {
            buffer.Clear();
            if (!_running) return;

            foreach (var kvp in _peerToConn)
            {
                if (!_established.Contains(kvp.Key)) continue;

                int ping = -1;
                var status = new SteamNetConnectionRealTimeStatus_t();
                var lanes = new SteamNetConnectionRealTimeLaneStatus_t();
                if (SteamNetworkingSockets.GetConnectionRealTimeStatus(kvp.Value, ref status, 0, ref lanes)
                    == EResult.k_EResultOK)
                {
                    ping = status.m_nPing;
                }

                bool relayed = false;
                string route = "경로 미상";
                if (SteamNetworkingSockets.GetConnectionInfo(kvp.Value, out SteamNetConnectionInfo_t info))
                {
                    uint relayPop = info.m_idPOPRelay.m_SteamNetworkingPOPID;
                    relayed = relayPop != 0;
                    route = relayed ? $"릴레이 #{relayPop}" : "직결(P2P)";
                }

                buffer.Add(new lk_PeerLinkInfo
                {
                    PeerId = kvp.Key,
                    PingMs = ping,
                    IsRelayed = relayed,
                    Route = route,
                });
            }
        }

        // ──────────────────────────────────────────────────────────────
        // peer 매핑
        // ──────────────────────────────────────────────────────────────

        private void RegisterPeer(HSteamNetConnection conn, int peerId)
        {
            _peerToConn[peerId] = conn;
            _connToPeer[conn] = peerId;
        }

        private void UnregisterPeer(HSteamNetConnection conn, int peerId)
        {
            _peerToConn.Remove(peerId);
            _connToPeer.Remove(conn);
        }

        // ──────────────────────────────────────────────────────────────

        private static bool EnsureSteamReady()
        {
            if (LockstepKit.Network.Steam.lk_SteamManager.IsInitialized) return true;

            Debug.LogError("[SteamTransport] 스팀이 초기화되지 않았다 — Steam 전송을 쓸 수 없다. " +
                           "스팀 경유 실행 또는 Steam 앱 ID 설정을 확인할 것.");
            return false;
        }

        /// <summary>
        /// 🔑 이탈 판정을 LiteNetLib 과 <b>같은 값</b>으로 맞춘다.
        /// 어긋나면 이탈 시점이 환경별로 갈려 승리 판정·재접속이 달라지고,
        /// <b>desync 가 아닌 것이 desync 처럼 보인다</b>(§2.2).
        ///
        /// <para>⚠️ C# 래퍼에는 <c>SetGlobalConfigValueInt32</c> 편의 함수가 없다 —
        /// 값 주소를 직접 넘기는 <c>SetConfigValue</c> 만 있다.</para>
        /// </summary>
        private void ApplyTimeoutConfig()
        {
            SetGlobalInt32(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_TimeoutConnected,
                           _config.DisconnectTimeoutMs);

            // 최초 연결 대기는 재시도 횟수까지 감안해 잡는다 (LiteNetLib: ReconnectDelay × MaxConnectAttempts).
            int initialTimeout = Mathf.Max(_config.DisconnectTimeoutMs,
                                           _config.ReconnectDelayMs * _config.MaxConnectAttempts);
            SetGlobalInt32(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_TimeoutInitial, initialTimeout);
        }

        private static void SetGlobalInt32(ESteamNetworkingConfigValue key, int value)
        {
            var handle = GCHandle.Alloc(value, GCHandleType.Pinned);
            try
            {
                SteamNetworkingUtils.SetConfigValue(
                    key,
                    ESteamNetworkingConfigScope.k_ESteamNetworkingConfig_Global,
                    IntPtr.Zero,
                    ESteamNetworkingConfigDataType.k_ESteamNetworkingConfig_Int32,
                    handle.AddrOfPinnedObject());
            }
            finally
            {
                handle.Free();
            }
        }
    }
}
