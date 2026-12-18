using System;
using System.Collections.Generic;

namespace LockstepKit.Optional.Steam
{
    /// <summary>
    /// [H3-DSd · D12 · D13] 방의 연결 방식 — 방 안 표시 · 매치 로그(<c>connectionKind</c>) · 방 목록 로비 데이터(<c>lk_kind</c>)가 같은 값을 쓴다.
    /// </summary>
    public enum lk_RoomConnectionKind
    {
        /// <summary>방장 PC 가 중계(현행). 방장이 나가면 판이 끝난다.</summary>
        P2P = 0,
        /// <summary>데디 서버 방 — 방 배정 관리자가 띄운 서버가 중계.</summary>
        Server = 1,
        /// <summary>서버 배정이 실패해 조용히 P2P 로 만든 방 (D13). 동작은 P2P 와 같고, 원인 추적용으로 구분만 한다.</summary>
        P2PFallback = 2,
    }

    public static class lk_RoomConnectionKindExt
    {
        /// <summary>로그 · 로비 데이터 값 — 매치 로그 칸과 같다.</summary>
        public static string ToKey(this lk_RoomConnectionKind k) =>
            k == lk_RoomConnectionKind.Server ? "server" : k == lk_RoomConnectionKind.P2PFallback ? "p2p_fallback" : "p2p";

        public static lk_RoomConnectionKind FromKey(string key) =>
            key == "server" ? lk_RoomConnectionKind.Server : key == "p2p_fallback" ? lk_RoomConnectionKind.P2PFallback : lk_RoomConnectionKind.P2P;
    }

    /// <summary>
    /// [D12] 서버 방을 스팀 로비에 올릴 때 싣는 값 — 서버 IP · 포트는 싣지 않는다(참가 토큰 받을 때만 알려 준다).
    /// 기본값(<see cref="lk_RoomConnectionKind.P2P"/>)이면 지금처럼 호스트 SteamID 를 싣는다.
    /// </summary>
    public struct lk_ServerRoomAdvert
    {
        public lk_RoomConnectionKind Kind;
        public string AllocatorUrl;
        public string RoomId;
    }

    /// <summary>
    /// 방 목록 한 줄. <b>UI 가 아는 유일한 방 표현</b>이다.
    ///
    /// <para>🔑 <see cref="JoinAddress"/> 가 핵심이다 — 스팀이면 호스트 SteamID64,
    /// 내부면 IP 문자열이 들어간다. UI 는 이 값을 그대로
    /// <c>lk_LobbyManager.JoinLobby(address, name, port)</c> 에 넘기기만 하면 되고,
    /// 어느 전송으로 갈지는 <c>lk_NetworkManager</c> 가 주소 모양을 보고 정한다.
    /// 덕분에 <b>UI 에는 "스팀이면 …" 분기가 하나도 없다.</b></para>
    /// </summary>
    public struct lk_RoomInfo
    {
        /// <summary>방 식별자 — 스팀 로비 SteamID64. 내부 모드에서는 0.</summary>
        public ulong RoomId;

        /// <summary>표시용 방 이름 (보통 호스트 이름).</summary>
        public string RoomName;

        /// <summary>참가에 쓸 주소 — 스팀이면 호스트 SteamID64 문자열, 내부면 IP.</summary>
        public string JoinAddress;

        /// <summary>참가에 쓸 포트.</summary>
        public int Port;

        public int MemberCount;
        public int MaxMembers;

        /// <summary>
        /// 호스트의 게임 버전.
        ///
        /// <para>⚠️ 버전이 다르면 <b>접속 즉시 desync</b> 한다(R-7). 목록에 띄우되
        /// 다른 버전은 참가를 막아야 한다 — 지금 <c>_gameVersion</c> 은 하드코딩이라
        /// 이 값이 항상 같게 나온다(§8-4b 미착수).</para>
        /// </summary>
        public string GameVersion;

        /// <summary>
        /// 접속 자리(사람)가 다 찼다 — 관전으로도 못 들어간다.
        /// <para>스팀 로비 인원 상한 = 플레이어 자리 + 관전 여유 자리(<c>lk_NetworkConst.MAX_SPECTATORS</c>).</para>
        /// </summary>
        public bool IsFull => MaxMembers > 0 && MemberCount >= MaxMembers;

        /// <summary>진영을 가진 참가자 수 (사람 + AI, 관전 제외). 호스트가 로비 데이터로 올린다.</summary>
        public int ActivePlayers;

        /// <summary>맵 정원 (진영 자리 수). 0 = 정보 없음(이 필드 이전 버전의 호스트).</summary>
        public int MapSlots;

        /// <summary>진영 자리는 찼고 관전으로만 들어갈 수 있다. 참가 자체는 막지 않는다(세션이 관전으로 받는다).</summary>
        public bool IsSpectateOnly => MapSlots > 0 && ActivePlayers >= MapSlots && !IsFull;

        /// <summary>
        /// 호스트까지 추정 핑(ms). 접속 없이 스팀 핑 위치끼리 계산한 값이다.
        /// <see cref="PING_UNKNOWN"/>(0) = 모름(호스트가 위치를 아직 안 올렸거나, 내 위치 측정이 덜 끝났다).
        /// <para>0 을 '모름' 으로 쓰는 이유 — 핑을 채우지 않는 경로(기본값)가 '0ms' 로 보이지 않게. 실측 0 은 1 로 올린다.</para>
        /// </summary>
        public int PingMs;

        public const int PING_UNKNOWN = 0;

        /// <summary>비밀번호 방 (H3-ROOMPW). 참가하려면 비밀번호 입력 창을 거친다.</summary>
        public bool HasPassword;

        /// <summary>
        /// 호스트가 고른 스테이지 id (H3-ROOMUI). 표시 이름은 보는 쪽이 자기 카탈로그 · 자기 언어로 바꾼다.
        /// 비어 있으면 정보 없음(이 필드 이전 버전의 호스트).
        /// </summary>
        public string MapId;
        public bool HasPing => PingMs > 0;

        /// <summary>
        /// 게임이 진행 중인 방 (H3-ROOMLIVE). 목록에 보이기만 하고 참가는 막는다 — 진행 중 입장(관전 포함)은 미지원.
        /// <para>호스트가 판 동안 로비를 닫지 않고 이 표시만 바꾼다. 이 필드 이전 버전의 호스트는 게임 시작 때 로비를 닫으므로 항상 거짓.</para>
        /// </summary>
        public bool IsPlaying;

        /// <summary>지금 누르면 들어갈 수 있는가 — 진영 자리든 관전이든. 목록 정렬(입장 가능한 방 위로)과 참가 버튼이 같은 판정을 쓴다.</summary>
        public bool IsEnterable => !IsFull && !IsPlaying;

        // ── [D12] 서버 방 — 로비 데이터 lk_kind · lk_alloc · lk_room ──
        /// <summary>연결 방식. 이 칸 이전 버전의 호스트는 P2P.</summary>
        public lk_RoomConnectionKind Kind;
        /// <summary>서버 방: 참가 토큰을 받을 방 배정 관리자 주소. <see cref="JoinAddress"/> 는 비어 있다.</summary>
        public string AllocatorUrl;
        /// <summary>서버 방: 관리자가 붙인 방 ID.</summary>
        public string ServerRoomId;
        public bool IsServerRoom => Kind == lk_RoomConnectionKind.Server;
    }

    /// <summary>
    /// 방 목록 공급자.
    ///
    /// <para>── 왜 인터페이스인가 ──────────────────────────────────────────
    /// 방 목록은 <b>스팀에만 있다.</b> 내부 개발·에디터는 IP 직접 입력이라 목록 개념이 없다.
    /// 그렇다고 UI 에 <c>if (스팀)</c> 을 넣으면 두 경로가 갈라지기 시작하므로
    /// (CLAUDE.md "오프라인 전용 분기 금지" 와 같은 이유), <b>"목록이 없는 공급자"</b> 를
    /// 하나 두고 UI 는 공급자만 본다.</para>
    ///
    /// <para>🔑 <see cref="IsAvailable"/> 이 거짓이면 UI 는 방 목록 버튼을 감추고
    /// 직접 입력 경로만 보여준다 — 그게 유일한 분기다.</para>
    /// </summary>
    public interface Ilk_RoomBrowser
    {
        /// <summary>이 공급자가 방 목록을 줄 수 있는가. 거짓이면 직접 입력만 쓴다.</summary>
        bool IsAvailable { get; }

        /// <summary>목록을 새로 요청 중인가 (UI 스피너용).</summary>
        bool IsRefreshing { get; }

        /// <summary>목록 갱신 요청. 결과는 <see cref="RoomListUpdated"/> 로 온다.</summary>
        void RefreshRoomList();

        /// <summary>마지막으로 받은 목록. 호출할 때마다 새 리스트를 만들지 않는다(GC).</summary>
        IReadOnlyList<lk_RoomInfo> Rooms { get; }

        /// <summary>목록이 갱신됐다.</summary>
        event Action RoomListUpdated;

        /// <summary>
        /// 외부에서 참가 요청이 들어왔다 (스팀 오버레이 초대 수락 · <c>+connect_lobby</c>).
        /// 인자는 <see cref="lk_RoomInfo.JoinAddress"/> 와 같은 성격의 주소다.
        /// </summary>
        event Action<lk_RoomInfo> JoinRequested;

        /// <summary>
        /// 호스트가 방을 연다 — 스팀이면 스팀 로비를 만든다.
        /// <para><paramref name="isPublic"/> 이 거짓이면 방 목록에 올리지 않는다 — 친구 목록 · 초대로만 들어온다.</para>
        /// <para><paramref name="hasPassword"/> 는 목록에 '잠김' 표시만 올린다. 비밀번호 값은 올리지 않는다 (H3-ROOMPW).</para>
        /// </summary>
        /// <para><paramref name="advert"/> — 서버 방이면 관리자 주소 · 방 ID 를 싣고 호스트 SteamID 는 싣지 않는다.
        /// P2P 전환 방이면 종류만 표시한다(D12 · D13). 생략하면 지금처럼 P2P.</para>
        void CreateRoom(string roomName, int maxMembers, int port, bool isPublic, bool hasPassword, lk_ServerRoomAdvert advert = default);

        /// <summary>
        /// 지금 들어가 있는 로비의 소유자가 나인가. 로비 데이터(인원 · 게임 중)는 소유자만 쓴다.
        /// <para>서버 방은 방장이 나가도 스팀이 다른 멤버에게 로비 소유권을 넘긴다 — 그 사람이 이어서 갱신한다(D12).</para>
        /// </summary>
        bool IsRoomOwner { get; }

        /// <summary>
        /// 호스트가 연 방의 진영 자리 현황(사람 + AI / 맵 정원)과 맵을 목록에 올린다. 방이 없으면 아무것도 하지 않는다.
        /// </summary>
        void UpdateOccupancy(int activePlayers, int mapSlots, string mapId);

        /// <summary>
        /// 호스트가 연 방을 '게임 중' 으로 표시한다 / 푼다 (H3-ROOMLIVE). 방이 없으면 아무것도 하지 않는다.
        /// <para>🔑 로비를 참가 불가(<c>SetLobbyJoinable(false)</c>)로 바꾸면 스팀이 <b>목록 조회에서도 빼 버린다.</b>
        /// 그래서 참가 차단은 표시 + 호스트 세션 거절로 하고, 로비 자체는 열어 둔다.</para>
        /// </summary>
        void SetPlaying(bool playing);

        /// <summary>방을 닫는다 / 나간다.</summary>
        void LeaveRoom();

        /// <summary>
        /// 이미 접속한 <b>서버 방</b>의 스팀 로비에 멤버로만 들어간다 — 참가 요청(<see cref="JoinRequested"/>)을 다시 일으키지 않는다.
        /// <para>D12: 서버 방 참가자는 로비에 남는다 → 방장이 나가도 스팀이 남은 사람에게 소유권을 넘겨 방이 목록에 남고,
        /// 서버 장애 때 로비 소유자가 새 호스트가 된다(H3-DSf 전제). 이미 그 로비에 있으면(초대로 들어옴) 아무것도 하지 않는다.
        /// 실패해도 게임 접속에는 영향이 없다(경고 로그만).</para>
        /// </summary>
        void AttachToRoom(ulong roomId);

        /// <summary>친구 초대 UI 를 띄운다 (스팀 오버레이). 지원하지 않으면 아무것도 하지 않는다.</summary>
        void ShowInviteDialog();

        /// <summary>초대 UI 를 띄울 수 있는 상태인가 (방을 연 뒤에만 참).</summary>
        bool CanInvite { get; }
    }

    /// <summary>
    /// 목록이 없는 공급자 — 내부 개발·에디터용.
    ///
    /// <para>아무것도 하지 않는다. UI 는 <see cref="IsAvailable"/> 이 거짓인 것만 보고
    /// 직접 입력(IP) 경로를 쓴다. 🔑 <b>이 구현이 있어야 UI 에서 null 검사와
    /// "스팀이냐" 분기가 사라진다.</b></para>
    /// </summary>
    public sealed class lk_NullRoomBrowser : Ilk_RoomBrowser
    {
        private static readonly lk_RoomInfo[] Empty = new lk_RoomInfo[0];

        public bool IsAvailable => false;
        public bool IsRefreshing => false;
        public bool CanInvite => false;
        public bool IsRoomOwner => false;

        public IReadOnlyList<lk_RoomInfo> Rooms => Empty;

#pragma warning disable 67   // 이벤트가 발화하지 않는 것이 이 구현의 의도다
        public event Action RoomListUpdated;
        public event Action<lk_RoomInfo> JoinRequested;
#pragma warning restore 67

        public void RefreshRoomList() { }
        public void CreateRoom(string roomName, int maxMembers, int port, bool isPublic, bool hasPassword, lk_ServerRoomAdvert advert = default) { }
        public void UpdateOccupancy(int activePlayers, int mapSlots, string mapId) { }
        public void SetPlaying(bool playing) { }
        public void LeaveRoom() { }
        public void AttachToRoom(ulong roomId) { }
        public void ShowInviteDialog() { }
    }
}
