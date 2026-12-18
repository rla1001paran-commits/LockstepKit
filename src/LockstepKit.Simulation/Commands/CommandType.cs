namespace LockstepKit.Simulation.Commands
{
    /// <summary>
    /// 범용 RTS 커맨드 타입.
    /// 새 게임 고유 커맨드는 <see cref="Custom"/> 페이로드나 100번대 이상으로 확장합니다.
    /// </summary>
    public enum CommandType : byte
    {
        None = 0,

        // 기본 유닛 명령 (1-19)
        Move = 1,
        Stop = 2,
        Attack = 3,
        AttackMove = 4,
        Patrol = 5,
        HoldPosition = 6,

        // 생산 / 건설 / 자원 / 연구 (20-49)
        Build = 20,
        CancelBuild = 21,
        Train = 22,
        CancelTrain = 23,
        Gather = 24,
        ReturnResource = 25,
        StartResearch = 26,
        CancelResearch = 27,
        SetRally = 28,
        DestroyBuilding = 29,

        // 능력 / 확장 (50+)
        UseAbility = 50,
        Custom = 100,
    }
}
