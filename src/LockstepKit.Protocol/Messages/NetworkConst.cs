namespace LockstepKit.Protocol.Messages
{
    /// <summary>
    /// 네트워크 관련 상수 단일 정의.
    /// 호스트·클라이언트·데디 서버가 반드시 동일한 값을 공유합니다.
    /// </summary>
    public static class NetworkConst
    {
        /// <summary>게임당 최대 플레이어 수 (사람 + AI).</summary>
        public const int MaxPlayers = 8;

        /// <summary>관전 여유 자리 수.</summary>
        public const int MaxSpectators = 4;

        /// <summary>방당 최대 동시 접속 인원 (사람 + 관전자).</summary>
        public const int MaxConnectedHumans = MaxPlayers + MaxSpectators;

        /// <summary>기본 접속 UDP 포트.</summary>
        public const int DefaultPort = 7777;

        /// <summary>
        /// 클라 ↔ 서버(데디 · P2P 호스트) 메시지 스키마 버전.
        /// 메시지 필드([Key(n)])·종류·방 규칙이 바뀌면 증가시킵니다.
        /// </summary>
        public const int ProtocolVersion = 1;
    }
}
