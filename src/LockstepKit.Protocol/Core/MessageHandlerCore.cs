using System;
using System.Collections.Generic;
using LiteNetLib.Utils;
using LockstepKit.Protocol.Messages;

namespace LockstepKit.Protocol
{
    /// <summary>
    /// 메시지 핸들러 디스패처 코어 (Pure C#).
    /// 핸들러 등록 전 도착한 메시지는 큐잉했다가 최초 등록 시 순서대로 전달합니다.
    /// 데디 서버의 <see cref="MessageType.RelayBundle"/> 묶음 메시지도 투명하게 풀어 디스패치합니다.
    /// </summary>
    public class MessageHandlerCore
    {
        private readonly Dictionary<MessageType, Action<int, NetDataReader>> _handlers
            = new Dictionary<MessageType, Action<int, NetDataReader>>();

        private class PendingMessage
        {
            public int PeerId;
            public byte[] Data;
        }

        private readonly Dictionary<MessageType, List<PendingMessage>> _pendingMessages
            = new Dictionary<MessageType, List<PendingMessage>>();

        private readonly NetDataReader _bundleItem = new NetDataReader();

        public event Action<MessageType> OnUnhandledMessage;
        public event Action<Exception> OnMessageError;

        public void RegisterHandler(MessageType type, Action<int, NetDataReader> handler)
        {
            bool isFirstHandler = !_handlers.ContainsKey(type);

            if (_handlers.ContainsKey(type))
                _handlers[type] += handler;
            else
                _handlers[type] = handler;

            if (isFirstHandler && _pendingMessages.TryGetValue(type, out var pending))
            {
                foreach (var msg in pending)
                {
                    var newReader = new NetDataReader(msg.Data);
                    try
                    {
                        handler?.Invoke(msg.PeerId, newReader);
                    }
                    catch (Exception e)
                    {
                        OnMessageError?.Invoke(e);
                    }
                }
                _pendingMessages.Remove(type);
            }
        }

        public void UnregisterHandler(MessageType type, Action<int, NetDataReader> handler)
        {
            if (_handlers.ContainsKey(type))
            {
                _handlers[type] -= handler;
                if (_handlers[type] == null)
                    _handlers.Remove(type);
            }
        }

        public void ClearHandlers(MessageType type) => _handlers.Remove(type);

        public void ClearAllHandlers()
        {
            _handlers.Clear();
            _pendingMessages.Clear();
        }

        public bool HandleMessage(int peerId, NetDataReader reader)
        {
            try
            {
                MessageType type = MessageSerializer.ReadMessageType(reader);

                if (type == MessageType.RelayBundle)
                    return HandleRelayBundle(peerId, reader);

                if (_handlers.TryGetValue(type, out var handler))
                {
                    handler?.Invoke(peerId, reader);
                    return true;
                }

                byte[] remainingData = reader.GetRemainingBytes();
                if (!_pendingMessages.ContainsKey(type))
                    _pendingMessages[type] = new List<PendingMessage>(8);

                _pendingMessages[type].Add(new PendingMessage
                {
                    PeerId = peerId,
                    Data = remainingData
                });
                OnUnhandledMessage?.Invoke(type);
                return false;
            }
            catch (Exception e)
            {
                OnMessageError?.Invoke(e);
                return false;
            }
        }

        private bool HandleRelayBundle(int peerId, NetDataReader reader)
        {
            int count = reader.GetUShort();
            byte[] raw = reader.RawData;
            for (int i = 0; i < count; i++)
            {
                int len = reader.GetUShort();
                int start = reader.Position;
                _bundleItem.SetSource(raw, start, start + len);
                HandleMessage(peerId, _bundleItem);
                reader.SkipBytes(len);
            }
            return true;
        }

        public bool HasHandler(MessageType type) => _handlers.ContainsKey(type);
        public int HandlerCount => _handlers.Count;
        public void Reset() => ClearAllHandlers();
    }
}
