using System;
using System.Collections.Generic;
using LiteNetLib;
using LiteNetLib.Utils;
using LockstepKit.Protocol.Messages;

namespace LockstepKit.Protocol.Transport
{
    /// <summary>피어 연결 품질 정보 (표시·진단 전용 — 시뮬레이션 사용 금지).</summary>
    public struct PeerLinkInfo
    {
        public int PeerId;
        public int PingMs;
        public bool IsRelayed;
        public string Route;
    }

    public enum TransportMode
    {
        LiteNetLib,
        Steam,
    }

    /// <summary>
    /// 전송 계층 추상화 인터페이스 (LiteNetLib / Steam SDR 등 소켓 교체용).
    /// peerId는 라우팅 토큰 전용이며 시뮬레이션 상태/해시/정렬에 넣지 않습니다.
    /// </summary>
    public interface ITransport
    {
        bool IsRunning { get; }
        int ConnectedPeersCount { get; }

        bool StartServer(int port);
        bool Connect(string address, int port);
        void Stop(bool disconnectPeers);
        void Poll();

        NetDataWriter GetWriter();
        void SendTo(int peerId, NetDataWriter writer, DeliveryMethod deliveryMethod);
        void SendToAll(NetDataWriter writer, DeliveryMethod deliveryMethod);
        void SendToAllExcept(NetDataWriter writer, int excludePeerId, DeliveryMethod deliveryMethod);
        void SendToFirstPeer(NetDataWriter writer, DeliveryMethod deliveryMethod);

        event Action<int> PeerConnected;
        event Action<int, string> PeerDisconnected;
        event Action<int, NetDataReader> DataReceived;

        void CollectPeerLinks(List<PeerLinkInfo> buffer);
    }

    /// <summary>
    /// 서버 전용 피어 제어 선택 인터페이스 (LiteNetLib 데디 서버용).
    /// </summary>
    public interface IPeerControl
    {
        void DisconnectPeer(int peerId);
        string GetPeerAddress(int peerId);
        int GetReliableBacklog(int peerId);
    }

    /// <summary>전송 계층 공통 설정 (이탈 판정 파라미터를 어댑터 간 동일하게 유지).</summary>
    public sealed class TransportConfig
    {
        public string ConnectionKey = "LockstepKit";
        public int MaxConnections = NetworkConst.MaxConnectedHumans;
        public int UpdateTimeMs = 15;
        public int DisconnectTimeoutMs = 10000;
        public int ReconnectDelayMs = 500;
        public int MaxConnectAttempts = 10;
    }
}
