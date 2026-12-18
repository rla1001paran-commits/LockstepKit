using MessagePack;

namespace LockstepKit.Simulation.Commands
{
    /// <summary>
    /// 범용 RTS 게임 커맨드 기본 클래스 (MessagePack Union).
    /// 좌표는 결정론 보장을 위해 고정소수점 정수(예: mm = unit * 1000 또는 그리드 정수)를 사용합니다.
    /// </summary>
    [MessagePackObject]
    [Union(0, typeof(MoveCommand))]
    [Union(1, typeof(StopCommand))]
    [Union(2, typeof(AttackCommand))]
    [Union(3, typeof(AttackMoveCommand))]
    [Union(4, typeof(PatrolCommand))]
    [Union(5, typeof(HoldPositionCommand))]
    [Union(6, typeof(BuildCommand))]
    [Union(7, typeof(CancelBuildCommand))]
    [Union(8, typeof(TrainCommand))]
    [Union(9, typeof(CancelTrainCommand))]
    [Union(10, typeof(GatherCommand))]
    [Union(11, typeof(ReturnResourceCommand))]
    [Union(12, typeof(StartResearchCommand))]
    [Union(13, typeof(CancelResearchCommand))]
    [Union(14, typeof(SetRallyCommand))]
    [Union(15, typeof(DestroyBuildingCommand))]
    [Union(16, typeof(UseAbilityCommand))]
    [Union(100, typeof(CustomCommand))]
    public abstract class GameCommand
    {
        [Key(0)] public abstract CommandType Type { get; }
        [Key(1)] public int PlayerId { get; set; }
        [Key(2)] public int[] UnitIds { get; set; }
        [Key(3)] public bool IsQueued { get; set; }
    }

    [MessagePackObject]
    public class MoveCommand : GameCommand
    {
        [IgnoreMember] public override CommandType Type => CommandType.Move;
        [Key(10)] public int TargetX { get; set; }
        [Key(11)] public int TargetZ { get; set; }
    }

    [MessagePackObject]
    public class StopCommand : GameCommand
    {
        [IgnoreMember] public override CommandType Type => CommandType.Stop;
    }

    [MessagePackObject]
    public class AttackCommand : GameCommand
    {
        [IgnoreMember] public override CommandType Type => CommandType.Attack;
        [Key(10)] public int TargetEntityId { get; set; }
    }

    [MessagePackObject]
    public class AttackMoveCommand : GameCommand
    {
        [IgnoreMember] public override CommandType Type => CommandType.AttackMove;
        [Key(10)] public int TargetX { get; set; }
        [Key(11)] public int TargetZ { get; set; }
    }

    [MessagePackObject]
    public class PatrolCommand : GameCommand
    {
        [IgnoreMember] public override CommandType Type => CommandType.Patrol;
        [Key(10)] public int TargetX { get; set; }
        [Key(11)] public int TargetZ { get; set; }
    }

    [MessagePackObject]
    public class HoldPositionCommand : GameCommand
    {
        [IgnoreMember] public override CommandType Type => CommandType.HoldPosition;
    }

    [MessagePackObject]
    public class BuildCommand : GameCommand
    {
        [IgnoreMember] public override CommandType Type => CommandType.Build;
        [Key(10)] public int BuildingTypeId { get; set; }
        [Key(11)] public int GridX { get; set; }
        [Key(12)] public int GridY { get; set; }
    }

    [MessagePackObject]
    public class CancelBuildCommand : GameCommand
    {
        [IgnoreMember] public override CommandType Type => CommandType.CancelBuild;
        [Key(10)] public int BuildingId { get; set; }
    }

    [MessagePackObject]
    public class TrainCommand : GameCommand
    {
        [IgnoreMember] public override CommandType Type => CommandType.Train;
        [Key(10)] public int BuildingId { get; set; }
        [Key(11)] public int UnitTypeId { get; set; }
    }

    [MessagePackObject]
    public class CancelTrainCommand : GameCommand
    {
        [IgnoreMember] public override CommandType Type => CommandType.CancelTrain;
        [Key(10)] public int BuildingId { get; set; }
        [Key(11)] public int QueueIndex { get; set; }
    }

    [MessagePackObject]
    public class GatherCommand : GameCommand
    {
        [IgnoreMember] public override CommandType Type => CommandType.Gather;
        [Key(10)] public int ResourceNodeId { get; set; }
    }

    [MessagePackObject]
    public class ReturnResourceCommand : GameCommand
    {
        [IgnoreMember] public override CommandType Type => CommandType.ReturnResource;
        [Key(10)] public int DropoffBuildingId { get; set; }
    }

    [MessagePackObject]
    public class StartResearchCommand : GameCommand
    {
        [IgnoreMember] public override CommandType Type => CommandType.StartResearch;
        [Key(10)] public int BuildingId { get; set; }
        [Key(11)] public int ResearchId { get; set; }
    }

    [MessagePackObject]
    public class CancelResearchCommand : GameCommand
    {
        [IgnoreMember] public override CommandType Type => CommandType.CancelResearch;
        [Key(10)] public int BuildingId { get; set; }
        [Key(11)] public int ResearchId { get; set; }
    }

    [MessagePackObject]
    public class SetRallyCommand : GameCommand
    {
        [IgnoreMember] public override CommandType Type => CommandType.SetRally;
        [Key(10)] public int BuildingId { get; set; }
        [Key(11)] public int TargetX { get; set; }
        [Key(12)] public int TargetZ { get; set; }
    }

    [MessagePackObject]
    public class DestroyBuildingCommand : GameCommand
    {
        [IgnoreMember] public override CommandType Type => CommandType.DestroyBuilding;
        [Key(10)] public int BuildingId { get; set; }
    }

    [MessagePackObject]
    public class UseAbilityCommand : GameCommand
    {
        [IgnoreMember] public override CommandType Type => CommandType.UseAbility;
        [Key(10)] public int AbilityId { get; set; }
        [Key(11)] public int TargetEntityId { get; set; }
        [Key(12)] public int TargetX { get; set; }
        [Key(13)] public int TargetZ { get; set; }
    }

    /// <summary>
    /// 게임별 확장 커맨드 — 키트 수정 없이 새 RTS 고유 명령을 직렬화해 실을 수 있습니다.
    /// </summary>
    [MessagePackObject]
    public class CustomCommand : GameCommand
    {
        [IgnoreMember] public override CommandType Type => CommandType.Custom;
        [Key(10)] public int SubType { get; set; }
        [Key(11)] public byte[] Payload { get; set; }
    }
}
