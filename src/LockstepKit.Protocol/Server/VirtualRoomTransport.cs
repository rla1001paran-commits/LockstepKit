using System;
using System.Collections.Generic;
using LiteNetLib;
using LiteNetLib.Utils;
using LockstepKit.Protocol.Transport;

namespace LockstepKit.Protocol.Server
{
    /// <summary>
    /// 단일 UDP 소켓(<see cref="ITransport"/>)을 여러 <see cref="ServerRoom"/>이 공유할 수 있게 해 주는
    /// 방 단위 가상 전송 계층 어댑터.
    /// <para>
    /// 각 <see cref="ServerRoom"/>은 자신이 소켓을 단독으로 점유하는 것처럼 동작하며,
    /// 실제 송수신은 소속된 <c>peerId</c> 집합에만 필터링되어 공유 소켓으로 전달됩니다.
    /// </para>
    /// </summary>
    public sealed class VirtualRoomTransport : ITransport, IPeerControl
    {
        private readonly ITransport _shared;
        private readonly IPeerControl _sharedControl;
        private readonly HashSet<int> _peers = new HashSet<int>();
        private readonly List<int> _peerSnapshot = new List<int>(16);
        private bool _stopped;

        public VirtualRoomTransport(ITransport sharedTransport)
        {
            _shared = sharedTransport ?? throw new ArgumentNullException(nameof(sharedTransport));
            _sharedControl = sharedTransport as IPeerControl;
        }

        public bool IsRunning => !_stopped && _shared.IsRunning;
        public int ConnectedPeersCount => _peers.Count;

        public event Action<int> PeerConnected;
        public event Action<int, string> PeerDisconnected;
        public event Action<int, NetDataReader> DataReceived;

        public bool StartServer(int port) => IsRunning;
        public bool Connect(string address, int port) => false;
        public void Poll() { }

        public void Stop(bool disconnectPeers)
        {
            if (_stopped) return;
            _stopped = true;
            if (disconnectPeers && _sharedControl != null && _peers.Count > 0)
            {
                _peerSnapshot.Clear();
                foreach (int id in _peers) _peerSnapshot.Add(id);
                for (int i = 0; i < _peerSnapshot.Count; i++)
                    _sharedControl.DisconnectPeer(_peerSnapshot[i]);
            }
            _peers.Clear();
        }

        public NetDataWriter GetWriter() => _shared.GetWriter();

        public void SendTo(int peerId, NetDataWriter writer, DeliveryMethod deliveryMethod)
        {
            if (_stopped || !_peers.Contains(peerId)) return;
            _shared.SendTo(peerId, writer, deliveryMethod);
        }

        public void SendToAll(NetDataWriter writer, DeliveryMethod deliveryMethod)
        {
            if (_stopped || _peers.Count == 0) return;
            foreach (int peerId in _peers)
                _shared.SendTo(peerId, writer, deliveryMethod);
        }

        public void SendToAllExcept(NetDataWriter writer, int excludePeerId, DeliveryMethod deliveryMethod)
        {
            if (_stopped || _peers.Count == 0) return;
            foreach (int peerId in _peers)
            {
                if (peerId == excludePeerId) continue;
                _shared.SendTo(peerId, writer, deliveryMethod);
            }
        }

        public void SendToFirstPeer(NetDataWriter writer, DeliveryMethod deliveryMethod)
        {
            if (_stopped || _peers.Count == 0) return;
            foreach (int peerId in _peers)
            {
                _shared.SendTo(peerId, writer, deliveryMethod);
                return;
            }
        }

        public void CollectPeerLinks(List<PeerLinkInfo> buffer)
        {
            if (buffer == null) return;
            buffer.Clear();
            if (_peers.Count == 0) return;

            var all = new List<PeerLinkInfo>(_shared.ConnectedPeersCount);
            _shared.CollectPeerLinks(all);
            for (int i = 0; i < all.Count; i++)
            {
                if (_peers.Contains(all[i].PeerId))
                    buffer.Add(all[i]);
            }
        }

        // ── IPeerControl ──

        public void DisconnectPeer(int peerId)
        {
            if (!_peers.Contains(peerId)) return;
            _sharedControl?.DisconnectPeer(peerId);
        }

        public string GetPeerAddress(int peerId)
        {
            return _sharedControl?.GetPeerAddress(peerId) ?? "";
        }

        public int GetReliableBacklog(int peerId)
        {
            return _sharedControl?.GetReliableBacklog(peerId) ?? 0;
        }

        // ── 라우터 내부 전달용 ──

        internal bool ContainsPeer(int peerId) => _peers.Contains(peerId);

        internal void CopyPeerIdsTo(List<int> target)
        {
            target.Clear();
            foreach (int id in _peers) target.Add(id);
        }

        internal void DispatchPeerConnected(int peerId)
        {
            if (_stopped) return;
            if (_peers.Add(peerId))
                PeerConnected?.Invoke(peerId);
        }

        internal void DispatchDataReceived(int peerId, NetDataReader reader)
        {
            if (_stopped || !_peers.Contains(peerId)) return;
            DataReceived?.Invoke(peerId, reader);
        }

        internal void DispatchPeerDisconnected(int peerId, string reason)
        {
            if (_peers.Remove(peerId))
                PeerDisconnected?.Invoke(peerId, reason);
        }
    }
}
