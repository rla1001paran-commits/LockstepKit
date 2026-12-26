namespace LockstepKit.Simulation.Commands
{
    /// <summary>
    /// 범용 RTS 게임 커맨드 기본 클래스.
    /// 좌표는 결정론 보장을 위해 고정소수점 정수(예: mm = unit * 1000 또는 그리드 정수)를 사용합니다.
    /// </summary>
    public abstract class GameCommand
    {
        public abstract CommandType Type { get; }
        public int PlayerId { get; set; }
        public int[] UnitIds { get; set; }
        public bool IsQueued { get; set; }
    }

    public class MoveCommand : GameCommand
    {
        public override CommandType Type => CommandType.Move;
        public int TargetX { get; set; }
        public int TargetZ { get; set; }
    }

    public class StopCommand : GameCommand
    {
        public override CommandType Type => CommandType.Stop;
    }

    public class AttackCommand : GameCommand
    {
        public override CommandType Type => CommandType.Attack;
        public int TargetEntityId { get; set; }
    }

    public class AttackMoveCommand : GameCommand
    {
        public override CommandType Type => CommandType.AttackMove;
        public int TargetX { get; set; }
        public int TargetZ { get; set; }
    }

    public class PatrolCommand : GameCommand
    {
        public override CommandType Type => CommandType.Patrol;
        public int TargetX { get; set; }
        public int TargetZ { get; set; }
    }

    public class HoldPositionCommand : GameCommand
    {
        public override CommandType Type => CommandType.HoldPosition;
    }

    public class BuildCommand : GameCommand
    {
        public override CommandType Type => CommandType.Build;
        public int BuildingTypeId { get; set; }
        public int GridX { get; set; }
        public int GridY { get; set; }
    }

    public class CancelBuildCommand : GameCommand
    {
        public override CommandType Type => CommandType.CancelBuild;
        public int BuildingId { get; set; }
    }

    public class TrainCommand : GameCommand
    {
        public override CommandType Type => CommandType.Train;
        public int BuildingId { get; set; }
        public int UnitTypeId { get; set; }
    }

    public class CancelTrainCommand : GameCommand
    {
        public override CommandType Type => CommandType.CancelTrain;
        public int BuildingId { get; set; }
        public int QueueIndex { get; set; }
    }

    public class GatherCommand : GameCommand
    {
        public override CommandType Type => CommandType.Gather;
        public int ResourceNodeId { get; set; }
    }

    public class ReturnResourceCommand : GameCommand
    {
        public override CommandType Type => CommandType.ReturnResource;
        public int DropoffBuildingId { get; set; }
    }

    public class StartResearchCommand : GameCommand
    {
        public override CommandType Type => CommandType.StartResearch;
        public int BuildingId { get; set; }
        public int ResearchId { get; set; }
    }

    public class CancelResearchCommand : GameCommand
    {
        public override CommandType Type => CommandType.CancelResearch;
        public int BuildingId { get; set; }
        public int ResearchId { get; set; }
    }

    public class SetRallyCommand : GameCommand
    {
        public override CommandType Type => CommandType.SetRally;
        public int BuildingId { get; set; }
        public int TargetX { get; set; }
        public int TargetZ { get; set; }
    }

    public class DestroyBuildingCommand : GameCommand
    {
        public override CommandType Type => CommandType.DestroyBuilding;
        public int BuildingId { get; set; }
    }

    public class UseAbilityCommand : GameCommand
    {
        public override CommandType Type => CommandType.UseAbility;
        public int AbilityId { get; set; }
        public int TargetEntityId { get; set; }
        public int TargetX { get; set; }
        public int TargetZ { get; set; }
    }

    /// <summary>
    /// 게임별 확장 커맨드 — 키트 수정 없이 새 RTS 고유 명령을 직렬화해 실을 수 있습니다.
    /// </summary>
    public class CustomCommand : GameCommand
    {
        public override CommandType Type => CommandType.Custom;
        public int SubType { get; set; }
        public byte[] Payload { get; set; }
    }
}
