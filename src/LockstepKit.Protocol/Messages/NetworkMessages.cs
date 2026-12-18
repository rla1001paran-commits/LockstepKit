using MessagePack;

namespace LockstepKit.Protocol.Messages
{
    #region 세션 관리 메시지

    [MessagePackObject]
    public struct JoinRequestMessage
    {
        [Key(0)] public string PlayerName;
        [Key(1)] public string Version;
        [Key(2)] public string Password;
        [Key(3)] public int ProtocolVersion;
        [Key(4)] public string JoinToken;
    }

    public enum JoinRejectCode
    {
        None = 0,
        PasswordRequired = 1,
        WrongPassword = 2,
        ProtocolMismatch = 3,
        AuthFailed = 4,
    }

    [MessagePackObject]
    public struct JoinResponseMessage
    {
        [Key(0)] public bool Accepted;
        [Key(1)] public int PlayerId;
        [Key(2)] public string RejectReason;
        [Key(3)] public int RejectCode;
        [Key(4)] public bool IsDedicatedServer;
    }

    [MessagePackObject]
    public struct PlayerInfo
    {
        [Key(0)] public int PlayerId;
        [Key(1)] public string PlayerName;
        [Key(2)] public bool IsReady;
        [Key(3)] public bool IsHost;
        [Key(4)] public int TeamId;
        [Key(5)] public int Faction;
        [Key(6)] public bool IsObserver;
        [Key(7)] public bool IsNonPlayer;
        [Key(8)] public int AiDifficulty;
        [Key(9)] public int ColorIndex;
        /// <summary>슬롯 그룹 자리 번호 + 1 (0 = 자리 없음).</summary>
        [Key(10)] public int SeatSlot;
        /// <summary>시작 위치 선택 번호 + 1 (0 = 무작위).</summary>
        [Key(11)] public int SpawnPick;
    }

    [MessagePackObject]
    public struct PlayerListMessage
    {
        [Key(0)] public PlayerInfo[] Players;
        [Key(1)] public int GameSpeed;
        [Key(2)] public string StageId;
    }

    [MessagePackObject]
    public struct RoomSettingsRequestMessage
    {
        [Key(0)] public string StageId;
        [Key(1)] public int GameSpeed;
        [Key(2)] public int MapSlotCount;
        [Key(3)] public int ColorCount;
        [Key(4)] public int[] SeatControls;
        [Key(5)] public int[] SeatTeams;
    }

    public enum LobbySlotEditOp
    {
        None = 0,
        RemoveAI = 1,
        SetAITeam = 2,
        SetAIDifficulty = 3,
        SetAIColor = 4,
        SetObserver = 5,
        SetAISpawnPick = 6,
    }

    [MessagePackObject]
    public struct LobbySlotEditRequestMessage
    {
        [Key(0)] public int Op;
        [Key(1)] public int TargetPlayerId;
        [Key(2)] public int Value;
        [Key(3)] public string Name;
    }

    [MessagePackObject]
    public struct AISlotRequestMessage
    {
        [Key(0)] public int Faction;
        [Key(1)] public int TeamId;
        [Key(2)] public int Difficulty;
        [Key(3)] public string PlayerName;
        [Key(4)] public int SeatSlot;
    }

    [MessagePackObject]
    public struct PlayerLeftMessage
    {
        [Key(0)] public int PlayerId;
        [Key(1)] public bool WasObserver;
    }

    [MessagePackObject]
    public struct PlayerReadyMessage
    {
        [Key(0)] public int PlayerId;
        [Key(1)] public bool IsReady;
    }

    [MessagePackObject]
    public struct PlayerUpdateMessage
    {
        [Key(0)] public PlayerInfo Player;
    }

    public enum ChatScope : byte
    {
        All = 0,
        Team = 1,
        Whisper = 2,
        System = 3,
    }

    [MessagePackObject]
    public struct ChatMessage
    {
        [Key(0)] public int PlayerId;
        [Key(1)] public string Message;
        [Key(2)] public byte Scope;
        [Key(3)] public int TargetPlayerId;
    }

    #endregion

    #region 게임 제어 메시지

    /// <summary>
    /// 게임 시작 메시지 (호스트/서버 권위).
    /// 게임별 커스텀 밸런스·규칙 설정은 <see cref="GameSettingsData"/>에 직렬화해 실어 전 클라·리플레이에 동일 적용합니다.
    /// </summary>
    [MessagePackObject]
    public struct GameStartMessage
    {
        [Key(0)] public uint RandomSeed;
        [Key(1)] public int StartTick;
        [Key(2)] public int TickRate;
        [Key(3)] public int InputDelay;
        [Key(4)] public string MapName;
        [Key(5)] public int SpeedMultiplier;
        /// <summary>게임별 호스트 권위 설정 직렬화 바이트 (선택 — 게임 측에서 정의).</summary>
        [Key(6)] public byte[] GameSettingsData;

        // ── 참가자 명부 (호스트 권위 — 관전자 제외, PlayerId 오름차순 병렬 배열) ──
        [Key(10)] public int[] RosterPlayerIds;
        [Key(11)] public int[] RosterFactions;
        [Key(12)] public int[] RosterIsAI;
        [Key(13)] public int[] RosterAiDifficulty;
        [Key(14)] public int[] RosterTeamIds;
        [Key(15)] public int[] RosterSlotIndex;
        [Key(16)] public int[] RosterColorIndices;
        [Key(17)] public int[] RosterSeatIndex;
    }

    [MessagePackObject]
    public struct StartGameRequestMessage
    {
        [Key(0)] public GameStartMessage Start;
    }

    [MessagePackObject]
    public struct SceneReadyMessage
    {
        [Key(0)] public int PlayerId;
    }

    [MessagePackObject]
    public struct GameSettingsMessage
    {
        [Key(0)] public string MapName;
        [Key(1)] public int MaxPlayers;
        [Key(2)] public int GameSpeed;
    }

    #endregion

    #region Lockstep 동기화 메시지

    [MessagePackObject]
    public struct TickInputMessage
    {
        [Key(0)] public int Tick;
        [Key(1)] public int PlayerId;
        [Key(2)] public byte[] CommandData;
    }

    [MessagePackObject]
    public struct TickInputAckMessage
    {
        [Key(0)] public int Tick;
        [Key(1)] public int PlayerId;
    }

    [MessagePackObject]
    public struct TickSyncMessage
    {
        [Key(0)] public int CurrentTick;
        [Key(1)] public long ServerTime;
    }

    [MessagePackObject]
    public struct StateHashMessage
    {
        [Key(0)] public int Tick;
        [Key(1)] public int PlayerId;
        [Key(2)] public uint Hash;
    }

    [MessagePackObject]
    public struct DesyncDetectedMessage
    {
        [Key(0)] public int Tick;
        [Key(1)] public int[] MismatchedPlayers;
    }

    [MessagePackObject]
    public struct DesyncStateReportMessage
    {
        [Key(0)] public int Tick;
        [Key(1)] public int PlayerId;
        [Key(2)] public uint FinalHash;
        [Key(3)] public string DetailedState;
    }

    #endregion

    #region 핑/퐁 메시지

    [MessagePackObject]
    public struct PingMessage
    {
        [Key(0)] public long Timestamp;
    }

    [MessagePackObject]
    public struct PongMessage
    {
        [Key(0)] public long OriginalTimestamp;
        [Key(1)] public long ServerTimestamp;
    }

    #endregion
}
