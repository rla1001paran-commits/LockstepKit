using System;
using LiteNetLib.Utils;
using MessagePack;

namespace LockstepKit.Protocol.Messages
{
    /// <summary>
    /// 메시지 직렬화/역직렬화 유틸리티 (MessagePack + LZ4 + LiteNetLib).
    /// </summary>
    public static class MessageSerializer
    {
        private static readonly MessagePackSerializerOptions Options =
            MessagePackSerializerOptions.Standard
                .WithCompression(MessagePackCompression.Lz4BlockArray);

        public static void WriteMessage<T>(NetDataWriter writer, MessageType type, T data)
        {
            writer.Put((byte)type);
            byte[] serialized = MessagePackSerializer.Serialize(data, Options);
            writer.PutBytesWithLength(serialized);
        }

        public static void WriteMessageType(NetDataWriter writer, MessageType type)
        {
            writer.Put((byte)type);
        }

        public static byte[] Serialize<T>(T data)
        {
            return MessagePackSerializer.Serialize(data, Options);
        }

        public static MessageType ReadMessageType(NetDataReader reader)
        {
            return (MessageType)reader.GetByte();
        }

        public static T ReadData<T>(NetDataReader reader)
        {
            byte[] data = reader.GetBytesWithLength();
            return MessagePackSerializer.Deserialize<T>(data, Options);
        }

        public static T Deserialize<T>(byte[] data)
        {
            return MessagePackSerializer.Deserialize<T>(data, Options);
        }

        public static (MessageType type, T data) ReadMessage<T>(NetDataReader reader)
        {
            var type = ReadMessageType(reader);
            var data = ReadData<T>(reader);
            return (type, data);
        }

        public static void PutIntArray(this NetDataWriter writer, int[] array)
        {
            if (array == null)
            {
                writer.Put(0);
                return;
            }
            writer.Put(array.Length);
            foreach (int value in array) writer.Put(value);
        }

        public static int[] GetIntArray(this NetDataReader reader)
        {
            int length = reader.GetInt();
            if (length == 0) return Array.Empty<int>();
            int[] array = new int[length];
            for (int i = 0; i < length; i++) array[i] = reader.GetInt();
            return array;
        }
    }
}
