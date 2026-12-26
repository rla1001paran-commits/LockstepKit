using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using LockstepKit.Core;
using LockstepKit.Core.Serialization;

namespace LockstepKit.Simulation.Commands
{
    /// <summary>
    /// 커맨드 직렬화/역직렬화 (외부 의존성 없는 경량 바이너리 + Deflate).
    /// </summary>
    public static class CommandSerializer
    {
        private static readonly List<GameCommand> EmptyCommandCache = new List<GameCommand>(0);

        public static void WarmupFormatters()
        {
            var dummy = new MoveCommand { PlayerId = 0, UnitIds = Array.Empty<int>() };
            byte[] data = Serialize(dummy);
            Deserialize(data);
        }

        public static byte[] Serialize(List<GameCommand> commands)
        {
            if (commands == null || commands.Count == 0)
                return Array.Empty<byte>();

            try
            {
                return BinaryCodec.Pack(bw =>
                {
                    bw.Write(commands.Count);
                    for (int i = 0; i < commands.Count; i++)
                        WriteCommand(bw, commands[i]);
                }, CompressionLevel.Fastest, commands.Count * 28);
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
                return BinaryCodec.Pack(bw =>
                {
                    bw.Write(1);
                    WriteCommand(bw, command);
                }, CompressionLevel.Fastest, 48);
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
                return BinaryCodec.Unpack(data, br =>
                {
                    int count = BinaryCodec.ReadArrayLength(br, 1);
                    if (count <= 0) return EmptyCommandCache;
                    var list = new List<GameCommand>(count);
                    for (int i = 0; i < count; i++)
                    {
                        var cmd = ReadCommand(br);
                        if (cmd != null) list.Add(cmd);
                    }
                    return list;
                });
            }
            catch (Exception e)
            {
                KitLog.Error(LogCategory.Lockstep, $"[CommandSerializer] 역직렬화 실패 ({data.Length}B)\n{e}");
                return EmptyCommandCache;
            }
        }

        private static void WriteCommand(BinaryWriter bw, GameCommand cmd)
        {
            if (cmd == null)
            {
                bw.Write((byte)CommandType.None);
                return;
            }

            bw.Write((byte)cmd.Type);
            bw.Write(cmd.PlayerId);
            BinaryCodec.WriteIntArray(bw, cmd.UnitIds);
            bw.Write(cmd.IsQueued);

            switch (cmd)
            {
                case MoveCommand m:
                    bw.Write(m.TargetX);
                    bw.Write(m.TargetZ);
                    break;
                case StopCommand _:
                    break;
                case AttackCommand a:
                    bw.Write(a.TargetEntityId);
                    break;
                case AttackMoveCommand am:
                    bw.Write(am.TargetX);
                    bw.Write(am.TargetZ);
                    break;
                case PatrolCommand p:
                    bw.Write(p.TargetX);
                    bw.Write(p.TargetZ);
                    break;
                case HoldPositionCommand _:
                    break;
                case BuildCommand b:
                    bw.Write(b.BuildingTypeId);
                    bw.Write(b.GridX);
                    bw.Write(b.GridY);
                    break;
                case CancelBuildCommand cb:
                    bw.Write(cb.BuildingId);
                    break;
                case TrainCommand t:
                    bw.Write(t.BuildingId);
                    bw.Write(t.UnitTypeId);
                    break;
                case CancelTrainCommand ct:
                    bw.Write(ct.BuildingId);
                    bw.Write(ct.QueueIndex);
                    break;
                case GatherCommand g:
                    bw.Write(g.ResourceNodeId);
                    break;
                case ReturnResourceCommand rr:
                    bw.Write(rr.DropoffBuildingId);
                    break;
                case StartResearchCommand sr:
                    bw.Write(sr.BuildingId);
                    bw.Write(sr.ResearchId);
                    break;
                case CancelResearchCommand cr:
                    bw.Write(cr.BuildingId);
                    bw.Write(cr.ResearchId);
                    break;
                case SetRallyCommand r:
                    bw.Write(r.BuildingId);
                    bw.Write(r.TargetX);
                    bw.Write(r.TargetZ);
                    break;
                case DestroyBuildingCommand db:
                    bw.Write(db.BuildingId);
                    break;
                case UseAbilityCommand ua:
                    bw.Write(ua.AbilityId);
                    bw.Write(ua.TargetEntityId);
                    bw.Write(ua.TargetX);
                    bw.Write(ua.TargetZ);
                    break;
                case CustomCommand cc:
                    bw.Write(cc.SubType);
                    BinaryCodec.WriteBytes(bw, cc.Payload);
                    break;
                default:
                    throw new NotSupportedException($"Unsupported GameCommand type: {cmd.GetType().Name}");
            }
        }

        private static GameCommand ReadCommand(BinaryReader br)
        {
            var type = (CommandType)br.ReadByte();
            if (type == CommandType.None) return null;

            int playerId = br.ReadInt32();
            int[] unitIds = BinaryCodec.ReadIntArray(br);
            bool isQueued = br.ReadBoolean();

            GameCommand cmd;
            switch (type)
            {
                case CommandType.Move:
                    cmd = new MoveCommand { TargetX = br.ReadInt32(), TargetZ = br.ReadInt32() };
                    break;
                case CommandType.Stop:
                    cmd = new StopCommand();
                    break;
                case CommandType.Attack:
                    cmd = new AttackCommand { TargetEntityId = br.ReadInt32() };
                    break;
                case CommandType.AttackMove:
                    cmd = new AttackMoveCommand { TargetX = br.ReadInt32(), TargetZ = br.ReadInt32() };
                    break;
                case CommandType.Patrol:
                    cmd = new PatrolCommand { TargetX = br.ReadInt32(), TargetZ = br.ReadInt32() };
                    break;
                case CommandType.HoldPosition:
                    cmd = new HoldPositionCommand();
                    break;
                case CommandType.Build:
                    cmd = new BuildCommand { BuildingTypeId = br.ReadInt32(), GridX = br.ReadInt32(), GridY = br.ReadInt32() };
                    break;
                case CommandType.CancelBuild:
                    cmd = new CancelBuildCommand { BuildingId = br.ReadInt32() };
                    break;
                case CommandType.Train:
                    cmd = new TrainCommand { BuildingId = br.ReadInt32(), UnitTypeId = br.ReadInt32() };
                    break;
                case CommandType.CancelTrain:
                    cmd = new CancelTrainCommand { BuildingId = br.ReadInt32(), QueueIndex = br.ReadInt32() };
                    break;
                case CommandType.Gather:
                    cmd = new GatherCommand { ResourceNodeId = br.ReadInt32() };
                    break;
                case CommandType.ReturnResource:
                    cmd = new ReturnResourceCommand { DropoffBuildingId = br.ReadInt32() };
                    break;
                case CommandType.StartResearch:
                    cmd = new StartResearchCommand { BuildingId = br.ReadInt32(), ResearchId = br.ReadInt32() };
                    break;
                case CommandType.CancelResearch:
                    cmd = new CancelResearchCommand { BuildingId = br.ReadInt32(), ResearchId = br.ReadInt32() };
                    break;
                case CommandType.SetRally:
                    cmd = new SetRallyCommand { BuildingId = br.ReadInt32(), TargetX = br.ReadInt32(), TargetZ = br.ReadInt32() };
                    break;
                case CommandType.DestroyBuilding:
                    cmd = new DestroyBuildingCommand { BuildingId = br.ReadInt32() };
                    break;
                case CommandType.UseAbility:
                    cmd = new UseAbilityCommand
                    {
                        AbilityId = br.ReadInt32(),
                        TargetEntityId = br.ReadInt32(),
                        TargetX = br.ReadInt32(),
                        TargetZ = br.ReadInt32()
                    };
                    break;
                case CommandType.Custom:
                    cmd = new CustomCommand
                    {
                        SubType = br.ReadInt32(),
                        Payload = BinaryCodec.ReadBytes(br)
                    };
                    break;
                default:
                    throw new InvalidDataException($"Unknown CommandType: {(byte)type}");
            }

            cmd.PlayerId = playerId;
            cmd.UnitIds = unitIds;
            cmd.IsQueued = isQueued;
            return cmd;
        }
    }
}
