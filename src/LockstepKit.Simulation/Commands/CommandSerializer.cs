using System;
using System.Collections.Generic;
using LockstepKit.Core;
using MessagePack;

namespace LockstepKit.Simulation.Commands
{
    /// <summary>
    /// 커맨드 직렬화/역직렬화 (MessagePack + LZ4).
    /// </summary>
    public static class CommandSerializer
    {
        private static readonly MessagePackSerializerOptions Options =
            MessagePackSerializerOptions.Standard
                .WithCompression(MessagePackCompression.Lz4BlockArray);

        private static readonly List<GameCommand> SingleCommandCache = new List<GameCommand>(1);
        private static readonly List<GameCommand> EmptyCommandCache = new List<GameCommand>(0);

        public static void WarmupFormatters()
        {
            var dummy = new List<GameCommand>(1)
            {
                new MoveCommand { PlayerId = 0, UnitIds = Array.Empty<int>() }
            };
            byte[] data = MessagePackSerializer.Serialize(dummy, Options);
            MessagePackSerializer.Deserialize<List<GameCommand>>(data, Options);
        }

        public static byte[] Serialize(List<GameCommand> commands)
        {
            if (commands == null || commands.Count == 0)
                return Array.Empty<byte>();

            try
            {
                return MessagePackSerializer.Serialize(commands, Options);
            }
            catch (Exception e)
            {
                KitLog.Error(LogCategory.Lockstep, $"[CommandSerializer] 직렬화 실패 (커맨드 {commands.Count}개)\n{e}");
                return Array.Empty<byte>();
            }
        }

        public static byte[] Serialize(GameCommand command)
        {
            if (command == null)
                return Array.Empty<byte>();

            try
            {
                SingleCommandCache.Clear();
                SingleCommandCache.Add(command);
                return MessagePackSerializer.Serialize(SingleCommandCache, Options);
            }
            catch (Exception e)
            {
                KitLog.Error(LogCategory.Lockstep, $"[CommandSerializer] 단일 직렬화 실패 type={command.Type}\n{e}");
                return Array.Empty<byte>();
            }
        }

        public static List<GameCommand> Deserialize(byte[] data)
        {
            if (data == null || data.Length == 0)
                return EmptyCommandCache;

            try
            {
                return MessagePackSerializer.Deserialize<List<GameCommand>>(data, Options);
            }
            catch (Exception e)
            {
                KitLog.Error(LogCategory.Lockstep, $"[CommandSerializer] 역직렬화 실패 ({data.Length}B)\n{e}");
                return EmptyCommandCache;
            }
        }
    }
}
