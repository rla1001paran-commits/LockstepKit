using System;
using System.Collections.Generic;
using LockstepKit.Core;

namespace LockstepKit.Simulation.Commands
{
    /// <summary>
    /// 커맨드 실행기 코어 (Pure C#).
    /// 역직렬화된 커맨드를 등록된 <see cref="ICommandHandler"/>로 디스패치합니다.
    /// </summary>
    public class CommandExecutorCore
    {
        private readonly Dictionary<CommandType, ICommandHandler> _handlers
            = new Dictionary<CommandType, ICommandHandler>();

        public event Action<GameCommand, int> OnCommandExecuted;
        public event Action<CommandType> OnUnhandledCommand;

        public void RegisterHandler(ICommandHandler handler)
        {
            if (handler == null) return;
            _handlers[handler.TargetType] = handler;
        }

        public void UnregisterHandler(CommandType type) => _handlers.Remove(type);
        public void ClearHandlers() => _handlers.Clear();
        public bool HasHandler(CommandType type) => _handlers.ContainsKey(type);
        public int HandlerCount => _handlers.Count;

        public void ExecuteCommands(int tick, int playerId, byte[] commandData)
        {
            if (commandData == null || commandData.Length == 0)
                return;

            List<GameCommand> commands = CommandSerializer.Deserialize(commandData);
            if (commands == null || commands.Count == 0)
                return;

            for (int i = 0; i < commands.Count; i++)
            {
                var cmd = commands[i];
                if (cmd == null) continue;
                cmd.PlayerId = playerId;
                ExecuteSingleCommand(cmd, tick);
            }
        }

        public void ExecuteSingleCommand(GameCommand command, int tick)
        {
            if (command == null) return;

            if (_handlers.TryGetValue(command.Type, out var handler))
            {
                try
                {
                    handler.Execute(command, tick);
                    OnCommandExecuted?.Invoke(command, tick);
                }
                catch (Exception e)
                {
                    KitLog.Error(LogCategory.Lockstep, $"[CommandExecutor] 실행 오류 (Tick {tick}, Type {command.Type}): {e}");
                }
            }
            else
            {
                OnUnhandledCommand?.Invoke(command.Type);
            }
        }
    }
}
