namespace LockstepKit.Protocol.Messages
{
    /// <summary>
    /// 네트워크 메시지 타입 정의.
    /// </summary>
    public enum MessageType : byte
    {
        // ========== 세션 관리 (1-19) ==========
        JoinRequest = 1,
        JoinResponse = 2,
        PlayerList = 3,
        PlayerReady = 4,
        PlayerLeft = 5,
        Chat = 6,
        PlayerUpdate = 7,
        RoomSettingsRequest = 8,
        AISlotRequest = 9,
        LobbySlotEditRequest = 10,

        // ========== 게임 제어 (20-39) ==========
        GameStart = 20,
        GamePause = 21,
        GameResume = 22,
        GameEnd = 23,
        GameSettings = 24,
        SceneReady = 25,
        StartGameRequest = 26,

        // ========== Lockstep 동기화 (40-59) ==========
        TickInput = 40,
        TickInputAck = 41,
        TickSync = 42,
        StateHash = 43,
        DesyncDetected = 44,
        DesyncStateReport = 45,
        RelayBundle = 46,
        SnapshotRequest = 47,
        SnapshotChunk = 48,
        SnapshotAck = 49,

        // ========== 디버그/테스트 (200-255) ==========
        Ping = 200,
        Pong = 201,
        Debug = 250,
    }
}
