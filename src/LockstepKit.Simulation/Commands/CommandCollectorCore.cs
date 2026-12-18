using System;
using System.Collections.Generic;

namespace LockstepKit.Simulation.Commands
{
    /// <summary>
    /// 틱당 로컬 커맨드 수집기 코어 (Pure C#).
    /// </summary>
    public class CommandCollectorCore
    {
        private readonly List<GameCommand> _pendingCommands = new List<GameCommand>(16);
        private int _localPlayerId;
        private int[] _selectedUnitIds = Array.Empty<int>();

        public int LocalPlayerId => _localPlayerId;
        public int PendingCount => _pendingCommands.Count;

        public void SetLocalPlayerId(int playerId) => _localPlayerId = playerId;

        public void SetSelectedUnits(int[] unitIds)
        {
            _selectedUnitIds = unitIds ?? Array.Empty<int>();
        }

        public void AddCommand(GameCommand command)
        {
            if (command == null) return;
            command.PlayerId = _localPlayerId;
            if (command.UnitIds == null)
                command.UnitIds = _selectedUnitIds;
            _pendingCommands.Add(command);
        }

        public void AddMoveCommand(int targetX, int targetZ, bool isQueued = false)
        {
            AddCommand(new MoveCommand
            {
                TargetX = targetX,
                TargetZ = targetZ,
                IsQueued = isQueued,
                UnitIds = (int[])_selectedUnitIds.Clone()
            });
        }

        public void AddStopCommand(bool isQueued = false)
        {
            AddCommand(new StopCommand
            {
                IsQueued = isQueued,
                UnitIds = (int[])_selectedUnitIds.Clone()
            });
        }

        public void AddAttackCommand(int targetEntityId, bool isQueued = false)
        {
            AddCommand(new AttackCommand
            {
                TargetEntityId = targetEntityId,
                IsQueued = isQueued,
                UnitIds = (int[])_selectedUnitIds.Clone()
            });
        }

        public void AddAttackMoveCommand(int targetX, int targetZ, bool isQueued = false)
        {
            AddCommand(new AttackMoveCommand
            {
                TargetX = targetX,
                TargetZ = targetZ,
                IsQueued = isQueued,
                UnitIds = (int[])_selectedUnitIds.Clone()
            });
        }

        public void AddCustomCommand(int subType, byte[] payload, bool isQueued = false)
        {
            AddCommand(new CustomCommand
            {
                SubType = subType,
                Payload = payload,
                IsQueued = isQueued,
                UnitIds = (int[])_selectedUnitIds.Clone()
            });
        }

        public byte[] FlushCommands()
        {
            if (_pendingCommands.Count == 0)
                return Array.Empty<byte>();

            byte[] data = CommandSerializer.Serialize(_pendingCommands);
            _pendingCommands.Clear();
            return data;
        }

        public void Clear()
        {
            _pendingCommands.Clear();
        }
    }
}
