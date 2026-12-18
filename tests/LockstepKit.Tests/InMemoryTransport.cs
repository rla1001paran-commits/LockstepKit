using System;
using System.Collections.Generic;
using LiteNetLib;
using LiteNetLib.Utils;
using LockstepKit.Protocol.Transport;

namespace LockstepKit.Tests
{
    /// <summary>
    /// 소켓/포트 없이 동일 프로세스 내에서 <see cref="ITransport"/> 기반 서버·클라이언트 통신을
    /// 결정론적으로 검증하기 위한 인메모리 루프백 전송 허브.
    /// </summary>
    internal sealed class InMemoryTransportHub
    {
        private readonly Dictionary<int, InMemoryEndpoint> _servers = new Dictionary<int, InMemoryEndpoint>();

        public ITransport CreateEndpoint() => new InMemoryEndpoint(this);

        internal bool RegisterServer(int port, InMemoryEndpoint server)
        {
            if (_servers.ContainsKey(port)) return false;
            _servers[port] = server;
            return true;
        }

        internal void UnregisterServer(int port, InMemoryEndpoint server)
        {
            if (_servers.TryGetValue(port, out var cur) && ReferenceEquals(cur, server))
                _servers.Remove(port);
        }

        internal bool TryGetServer(int port, out InMemoryEndpoint server) => _servers.TryGetValue(port, out server);
    }

    internal sealed class InMemoryEndpoint : ITransport, IPeerControl
    {
        private readonly InMemoryTransportHub _hub;
        private readonly Dictionary<int, (InMemoryEndpoint Remote, int RemotePeerId)> _peers = new Dictionary<int, (InMemoryEndpoint, int)>();
        private readonly Queue<Action> _inbox = new Queue<Action>();
        private readonly NetDataWriter _writer = new NetDataWriter();
        private readonly NetDataReader _reader = new NetDataReader();
        private int _nextPeerId = 1;
        private int _boundPort = -1;

        public InMemoryEndpoint(InMemoryTransportHub hub) => _hub = hub;

        public bool IsRunning { get; private set; }
        public int ConnectedPeersCount => _peers.Count;

        public event Action<int> PeerConnected;
        public event Action<int, string> PeerDisconnected;
        public event Action<int, NetDataReader> DataReceived;

        public bool StartServer(int port)
        {
            if (!_hub.RegisterServer(port, this)) return false;
            _boundPort = port;
            IsRunning = true;
            return true;
        }

        public bool Connect(string address, int port)
        {
            if (!_hub.TryGetServer(port, out var server)) return false;
            IsRunning = true;

            int clientPeerIdOnServer = server._nextPeerId++;
            int serverPeerIdOnClient = _nextPeerId++;

            server._peers[clientPeerIdOnServer] = (this, serverPeerIdOnClient);
            _peers[serverPeerIdOnClient] = (server, clientPeerIdOnServer);

            server._inbox.Enqueue(() => server.PeerConnected?.Invoke(clientPeerIdOnServer));
            _inbox.Enqueue(() => PeerConnected?.Invoke(serverPeerIdOnClient));
            return true;
        }

        public void Stop(bool disconnectPeers)
        {
            IsRunning = false;
            if (_boundPort >= 0)
            {
                _hub.UnregisterServer(_boundPort, this);
                _boundPort = -1;
            }
            if (disconnectPeers)
            {
                foreach (var kv in new List<KeyValuePair<int, (InMemoryEndpoint Remote, int RemotePeerId)>>(_peers))
                {
                    var remote = kv.Value.Remote;
                    int rpid = kv.Value.RemotePeerId;
                    remote._inbox.Enqueue(() =>
                    {
                        remote._peers.Remove(rpid);
                        remote.PeerDisconnected?.Invoke(rpid, "DisconnectPeerCalled");
                    });
                }
            }
            _peers.Clear();
            _inbox.Clear();
        }

        public void Poll()
        {
            int count = _inbox.Count;
            for (int i = 0; i < count; i++)
                _inbox.Dequeue()?.Invoke();
        }

        public NetDataWriter GetWriter()
        {
            _writer.Reset();
            return _writer;
        }

        public void SendTo(int peerId, NetDataWriter writer, DeliveryMethod deliveryMethod)
        {
            if (!_peers.TryGetValue(peerId, out var target)) return;
            byte[] copy = new byte[writer.Length];
            Buffer.BlockCopy(writer.Data, 0, copy, 0, writer.Length);
            var remote = target.Remote;
            int senderIdOnRemote = target.RemotePeerId;
            remote._inbox.Enqueue(() =>
            {
                remote._reader.SetSource(copy, 0, copy.Length);
                remote.DataReceived?.Invoke(senderIdOnRemote, remote._reader);
            });
        }

        public void SendToAll(NetDataWriter writer, DeliveryMethod deliveryMethod)
        {
            foreach (int pid in _peers.Keys) SendTo(pid, writer, deliveryMethod);
        }

        public void SendToAllExcept(NetDataWriter writer, int excludePeerId, DeliveryMethod deliveryMethod)
        {
            foreach (int pid in _peers.Keys)
                if (pid != excludePeerId) SendTo(pid, writer, deliveryMethod);
        }

        public void SendToFirstPeer(NetDataWriter writer, DeliveryMethod deliveryMethod)
        {
            foreach (int pid in _peers.Keys) { SendTo(pid, writer, deliveryMethod); return; }
        }

        public void CollectPeerLinks(List<PeerLinkInfo> buffer)
        {
            buffer.Clear();
            foreach (int pid in _peers.Keys)
                buffer.Add(new PeerLinkInfo { PeerId = pid, PingMs = 0, IsRelayed = false, Route = "InMemory" });
        }

        public void DisconnectPeer(int peerId)
        {
            if (!_peers.TryGetValue(peerId, out var target)) return;
            _peers.Remove(peerId);
            var remote = target.Remote;
            int rpid = target.RemotePeerId;
            _inbox.Enqueue(() => PeerDisconnected?.Invoke(peerId, "Kicked"));
            remote._inbox.Enqueue(() =>
            {
                remote._peers.Remove(rpid);
                remote.PeerDisconnected?.Invoke(rpid, "Kicked");
            });
        }

        public string GetPeerAddress(int peerId) => "127.0.0.1";
        public int GetReliableBacklog(int peerId) => 0;
    }
}
