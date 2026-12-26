namespace LockstepKit.Protocol.Messages
{
    #region 세션 관리 메시지

    public struct JoinRequestMessage
    {
        public string PlayerName;
        public string Version;
        public string Password;
        public int ProtocolVersion;
        public string JoinToken;
    }

    public enum JoinRejectCode
    {
        None = 0,
        PasswordRequired = 1,
        WrongPassword = 2,
        ProtocolMismatch = 3,
        AuthFailed = 4,
    }

    public struct JoinResponseMessage
    {
        public bool Accepted;
        public int PlayerId;
        public string RejectReason;
        public int RejectCode;
        public bool IsDedicatedServer;
    }

    public struct PlayerInfo
    {
        public int PlayerId;
        public string PlayerName;
        public bool IsReady;
        public bool IsHost;
        public int TeamId;
        public int Faction;
        public bool IsObserver;
        public bool IsNonPlayer;
        public int AiDifficulty;
        public int ColorIndex;
        /// <summary>슬롯 그룹 자리 번호 + 1 (0 = 자리 없음).</summary>
        public int SeatSlot;
        /// <summary>시작 위치 선택 번호 + 1 (0 = 무작위).</summary>
        public int SpawnPick;
    }

    public struct PlayerListMessage
    {
        public PlayerInfo[] Players;
        public int GameSpeed;
        public string StageId;
    }

    public struct RoomSettingsRequestMessage
    {
        public string StageId;
        public int GameSpeed;
        public int MapSlotCount;
        public int ColorCount;
        public int[] SeatControls;
        public int[] SeatTeams;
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

    public struct LobbySlotEditRequestMessage
    {
        public int Op;
        public int TargetPlayerId;
        public int Value;
        public string Name;
    }

    public struct AISlotRequestMessage
    {
        public int Faction;
        public int TeamId;
        public int Difficulty;
        public string PlayerName;
        public int SeatSlot;
    }

    public struct PlayerLeftMessage
    {
        public int PlayerId;
        public bool WasObserver;
    }

    public struct PlayerReadyMessage
    {
        public int PlayerId;
        public bool IsReady;
    }

    public struct PlayerUpdateMessage
    {
        public PlayerInfo Player;
    }

    public enum ChatScope : byte
    {
        All = 0,
        Team = 1,
        Whisper = 2,
        System = 3,
    }

    public struct ChatMessage
    {
        public int PlayerId;
        public string Message;
        public byte Scope;
        public int TargetPlayerId;
    }

    #endregion

    #region 게임 제어 메시지

    /// <summary>
    /// 게임 시작 메시지 (호스트/서버 권위).
    /// 게임별 커스텀 밸런스·규칙 설정은 <see cref="GameSettingsData"/>에 직렬화해 실어 전 클라·리플레이에 동일 적용합니다.
    /// </summary>
    public struct GameStartMessage
    {
        public uint RandomSeed;
        public int StartTick;
        public int TickRate;
        public int InputDelay;
        public string MapName;
        public int SpeedMultiplier;
        /// <summary>게임별 호스트 권위 설정 직렬화 바이트 (선택 — 게임 측에서 정의).</summary>
        public byte[] GameSettingsData;

        // ── 참가자 명부 (호스트 권위 — 관전자 제외, PlayerId 오름차순 병렬 배열) ──
        public int[] RosterPlayerIds;
        public int[] RosterFactions;
        public int[] RosterIsAI;
        public int[] RosterAiDifficulty;
        public int[] RosterTeamIds;
        public int[] RosterSlotIndex;
        public int[] RosterColorIndices;
        public int[] RosterSeatIndex;
    }

    public struct StartGameRequestMessage
    {
        public GameStartMessage Start;
    }

    public struct SceneReadyMessage
    {
        public int PlayerId;
    }

    public struct GameSettingsMessage
    {
        public string MapName;
        public int MaxPlayers;
        public int GameSpeed;
    }

    #endregion

    #region Lockstep 동기화 메시지

    public struct TickInputMessage
    {
        public int Tick;
        public int PlayerId;
        public byte[] CommandData;
    }

    public struct TickInputAckMessage
    {
        public int Tick;
        public int PlayerId;
    }

    public struct TickSyncMessage
    {
        public int CurrentTick;
        public long ServerTime;
    }

    public struct StateHashMessage
    {
        public int Tick;
        public int PlayerId;
        public uint Hash;
    }

    public struct DesyncDetectedMessage
    {
        public int Tick;
        public int[] MismatchedPlayers;
    }

    public struct DesyncStateReportMessage
    {
        public int Tick;
        public int PlayerId;
        public uint FinalHash;
        public string DetailedState;
    }

    #endregion

    #region 핑/퐁 메시지

    public struct PingMessage
    {
        public long Timestamp;
    }

    public struct PongMessage
    {
        public long OriginalTimestamp;
        public long ServerTimestamp;
    }

    #endregion

    #region 스냅샷 동기화 (재접속 · 중도 관전 · 단계적 Desync 복구)

    public enum SnapshotRequestReason : byte
    {
        Reconnect = 0,
        LateJoinObserver = 1,
        DesyncRecovery = 2,
    }

    public struct SnapshotRequestMessage
    {
        public int TargetPlayerId;
        public byte Reason;
        public int RequestedTick;
    }

    public struct SnapshotChunkMessage
    {
        public int TransferId;
        public int TargetPlayerId;
        public int SnapshotTick;
        public int ChunkIndex;
        public int TotalChunks;
        public int TotalBytes;
        public bool IsCompressed;
        public byte[] Data;
    }

    public struct SnapshotAckMessage
    {
        public int TransferId;
        public int TargetPlayerId;
        public int RestoredTick;
        public bool Success;
    }

    #endregion
}
