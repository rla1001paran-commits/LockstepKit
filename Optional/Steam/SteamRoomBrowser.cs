using System;
using System.Collections.Generic;
using UnityEngine;
using Steamworks;
using LockstepKit.Core;
using LockstepKit.Optional.Steam;

namespace LockstepKit.Optional.Steam
{
    /// <summary>
    /// 스팀 로비 기반 방 목록 (<see cref="Ilk_RoomBrowser"/> 구현).
    ///
    /// <para>── 무엇을 푸는가 ──────────────────────────────────────────────
    /// SDR 은 <b>SteamID 로만</b> 붙는다(§8-4). 그런데 상대의 SteamID 를 알 방법이 없으면
    /// 접속 자체가 불가능하다 — 스팀 로비가 그 자리를 채운다.
    /// 로비는 <b>"호스트 SteamID 를 배달하는 게시판"</b> 이고, 실제 게임 통신은 로비가 아니라
    /// SDR 연결로 흐른다. 로비 채팅·멤버 목록은 쓰지 않는다.</para>
    ///
    /// <para>🔑 <b>로비 데이터에 호스트 SteamID 를 박는다.</b> <c>GetLobbyOwner</c> 로도 얻을 수 있지만,
    /// 목록 조회 결과에는 소유자 정보가 늘 채워져 있지 않다(로비에 들어가야 확실해진다).
    /// 데이터 키는 목록 단계에서 바로 읽히므로 <b>방 목록만 보고 참가 주소를 만들 수 있다.</b></para>
    ///
    /// <para>⚠️ <b>미검증 코드다 (2026-09-12).</b> Steam 전송과 같은 이유로
    /// PC 2대 + 계정 2개가 있어야 실행 검증이 된다.</para>
    /// </summary>
    public sealed class lk_SteamRoomBrowser : Ilk_RoomBrowser, IDisposable
    {
        // ── 로비 데이터 키 ──────────────────────────────────────────────
        //   목록 조회 단계에서 읽히므로 방 목록 표시에 필요한 것만 넣는다.
        private const string KEY_HOST_STEAMID = "lk_host";
        private const string KEY_ROOM_NAME    = "lk_name";
        private const string KEY_PORT         = "lk_port";
        private const string KEY_VERSION      = "lk_ver";
        private const string KEY_PLAYERS      = "lk_players"; // 진영 참가자(사람 + AI) — 스팀 인원은 사람만 센다
        private const string KEY_SLOTS        = "lk_slots";   // 맵 정원
        private const string KEY_PING_LOC     = "lk_pingloc"; // 호스트의 스팀 핑 위치 — 참가자가 접속 없이 핑을 추정한다
        private const string KEY_LOCKED       = "lk_locked";  // "1" = 비밀번호 방. 비밀번호 값은 올리지 않는다 (H3-ROOMPW)
        private const string KEY_MAP          = "lk_map";     // 호스트가 고른 스테이지 id (H3-ROOMUI)
        private const string KEY_PLAYING      = "lk_playing"; // "1" = 게임 진행 중 — 목록에 보이되 참가 불가 (H3-ROOMLIVE)
        // [D12] 서버 방 — 호스트 SteamID · 포트 대신 관리자 주소 · 방 ID. 서버 IP 는 싣지 않는다(참가 토큰 받을 때만 알려 준다)
        private const string KEY_KIND         = "lk_kind";    // server · p2p · p2p_fallback (없으면 p2p — 이전 버전 호스트)
        private const string KEY_ALLOC        = "lk_alloc";   // 서버 방: 방 배정 관리자 주소
        private const string KEY_SERVER_ROOM  = "lk_room";    // 서버 방: 관리자 방 ID

        /// <summary>목록 필터용 태그. 다른 빌드/테스트 로비가 섞이지 않게 한다.</summary>
        private const string KEY_TAG   = "lk_tag";
        private const string TAG_VALUE = "lk_match";

        private const int MAX_RESULTS = 50;

        /// <summary>
        /// 목록 조회 타임아웃(초).
        ///
        /// <para>🔑 없으면 <b>새로고침 버튼이 영구히 잠긴다.</b>
        /// <c>IsRefreshing</c> 은 콜백에서만 풀리는데, 콜백이 유실되면 재진입 차단이
        /// 영원히 걸린 채로 남는다 — 사용자 입장에선 "버튼이 안 먹는다" 로만 보인다.</para>
        /// </summary>
        private const float REFRESH_TIMEOUT_SEC = 10f;

        private float _refreshDeadline;

        private readonly List<lk_RoomInfo> _rooms = new List<lk_RoomInfo>(MAX_RESULTS);

        private CSteamID _currentLobby = CSteamID.Nil;
        private int _pendingPort;
        private string _pendingRoomName;
        private int _pendingMaxMembers;
        private bool _pendingLocked;
        private lk_ServerRoomAdvert _pendingAdvert;

        private CallResult<LobbyCreated_t> _lobbyCreated;
        private CallResult<LobbyMatchList_t> _lobbyMatchList;
        private CallResult<LobbyEnter_t> _lobbyEnter;
        private CallResult<LobbyEnter_t> _lobbyAttach;          // 서버 방 멤버로만 입장 — 참가 요청을 다시 일으키지 않는다(D12)
        private Callback<GameLobbyJoinRequested_t> _joinRequested;
        private Callback<SteamRelayNetworkStatus_t> _relayStatus;
        private Callback<LobbyChatUpdate_t> _memberChanged;     // 멤버 들고 남 · 소유권 이동 기록(H3-DSf 확인용)

        /// <summary>멤버로 들어가는 중인 로비. 응답 전에 방을 나가면 비워 두어, 늦게 온 입장 결과에서 바로 나온다.</summary>
        private CSteamID _attachLobby = CSteamID.Nil;

        /// <summary>로비에 핑 위치를 올렸는가. 측정이 로비 생성보다 늦게 끝나면 릴레이 콜백에서 올린다.</summary>
        private bool _pingLocationPublished;

        public lk_SteamRoomBrowser()
        {
            if (!lk_SteamManager.IsInitialized) return;

            _lobbyCreated   = CallResult<LobbyCreated_t>.Create(OnLobbyCreated);
            _lobbyMatchList = CallResult<LobbyMatchList_t>.Create(OnLobbyMatchList);
            _lobbyEnter     = CallResult<LobbyEnter_t>.Create(OnLobbyEnter);
            _lobbyAttach    = CallResult<LobbyEnter_t>.Create(OnLobbyAttached);
            _memberChanged  = Callback<LobbyChatUpdate_t>.Create(OnLobbyMemberChanged);

            // 오버레이에서 "친구 참가" 를 눌렀을 때. 게임이 이미 떠 있는 경우의 경로다.
            _joinRequested = Callback<GameLobbyJoinRequested_t>.Create(OnGameLobbyJoinRequested);

            // 🔑 핑 위치는 릴레이 측정이 끝나야 나온다(수 초). 지금 바로 시작해야
            //   방 목록을 처음 열 때 핑이 비어 보이지 않는다. 연결 시 어차피 하는 초기화라 비용 차이는 없다.
            _relayStatus = Callback<SteamRelayNetworkStatus_t>.Create(OnRelayNetworkStatus);
            SteamNetworkingUtils.InitRelayNetworkAccess();
        }

        public bool IsAvailable => lk_SteamManager.IsInitialized;

        /// <summary>조회 중인가. 타임아웃이 지나면 스스로 풀린다.</summary>
        public bool IsRefreshing
        {
            get
            {
                if (_isRefreshing && Time.unscaledTime > _refreshDeadline)
                {
                    Debug.LogWarning("[SteamRoom] 방 목록 조회 응답이 없어 대기를 푼다 " +
                                     "— 다시 시도할 수 있다");
                    _isRefreshing = false;
                }
                return _isRefreshing;
            }
            private set => _isRefreshing = value;
        }

        private bool _isRefreshing;
        public bool CanInvite => IsAvailable && _currentLobby != CSteamID.Nil;

        public bool IsRoomOwner => IsAvailable && _currentLobby != CSteamID.Nil
                                   && SteamMatchmaking.GetLobbyOwner(_currentLobby) == SteamUser.GetSteamID();

        public IReadOnlyList<lk_RoomInfo> Rooms => _rooms;

        public event Action RoomListUpdated;
        public event Action<lk_RoomInfo> JoinRequested;

        // ──────────────────────────────────────────────────────────────
        // 방 열기
        // ──────────────────────────────────────────────────────────────

        public void CreateRoom(string roomName, int maxMembers, int port, bool isPublic, bool hasPassword, lk_ServerRoomAdvert advert = default)
        {
            if (!IsAvailable)
            {
                Debug.LogWarning("[SteamRoom] 스팀이 초기화되지 않아 로비를 만들 수 없다");
                return;
            }

            if (_currentLobby != CSteamID.Nil)
            {
                Debug.LogWarning("[SteamRoom] 이미 로비가 있다 — 먼저 나간다");
                LeaveRoom();
            }

            // 콜백에서 써야 하므로 붙들어 둔다 (CreateLobby 는 비동기다).
            _pendingRoomName   = string.IsNullOrEmpty(roomName) ? "LockstepKit" : roomName;
            _pendingMaxMembers = Mathf.Max(2, maxMembers);
            _pendingPort       = port;
            _pendingLocked     = hasPassword;
            _pendingAdvert     = advert;

            // 비공개 = 친구 전용 로비. 방 목록 조회(RequestLobbyList)에는 공개 로비만 나오므로 목록에서 빠지고,
            //   친구는 스팀 친구 목록의 '게임 참가' 로, 그 밖은 초대로만 들어온다.
            var lobbyType = isPublic ? ELobbyType.k_ELobbyTypePublic : ELobbyType.k_ELobbyTypeFriendsOnly;
            var call = SteamMatchmaking.CreateLobby(lobbyType, _pendingMaxMembers);
            _lobbyCreated.Set(call);

            Debug.Log($"[SteamRoom] 로비 생성 요청 — '{_pendingRoomName}', 최대 {_pendingMaxMembers}명, {(isPublic ? "공개" : "친구 전용")}");
        }

        private void OnLobbyCreated(LobbyCreated_t cb, bool ioFailure)
        {
            if (ioFailure || cb.m_eResult != EResult.k_EResultOK)
            {
                Debug.LogError($"[SteamRoom] 로비 생성 실패 — {(ioFailure ? "IOFailure" : cb.m_eResult.ToString())}");
                return;
            }

            _currentLobby = new CSteamID(cb.m_ulSteamIDLobby);

            // 🔑 참가자가 목록 단계에서 바로 읽을 수 있도록 데이터를 박는다.
            //   서버 방(D12)은 호스트 SteamID · 포트 대신 관리자 주소 · 방 ID — 참가자는 관리자에서 토큰과 서버 주소를 받는다.
            bool serverRoom = _pendingAdvert.Kind == lk_RoomConnectionKind.Server;
            string hostId = serverRoom ? string.Empty : SteamUser.GetSteamID().m_SteamID.ToString();
            SteamMatchmaking.SetLobbyData(_currentLobby, KEY_TAG, TAG_VALUE);
            SteamMatchmaking.SetLobbyData(_currentLobby, KEY_KIND, _pendingAdvert.Kind.ToKey());
            SteamMatchmaking.SetLobbyData(_currentLobby, KEY_HOST_STEAMID, hostId);
            SteamMatchmaking.SetLobbyData(_currentLobby, KEY_ROOM_NAME, _pendingRoomName);
            SteamMatchmaking.SetLobbyData(_currentLobby, KEY_PORT, serverRoom ? "0" : _pendingPort.ToString());
            if (serverRoom)
            {
                SteamMatchmaking.SetLobbyData(_currentLobby, KEY_ALLOC, _pendingAdvert.AllocatorUrl ?? string.Empty);
                SteamMatchmaking.SetLobbyData(_currentLobby, KEY_SERVER_ROOM, _pendingAdvert.RoomId ?? string.Empty);
            }
            // 🔑 버전 게이트와 <b>같은 소스</b>여야 한다. Application.version 을 쓰면
            //   목록엔 "참가 가능" 인데 호스트가 거절하는 엇갈림이 난다.
            SteamMatchmaking.SetLobbyData(_currentLobby, KEY_VERSION, lk_BuildVersion.Current);
            SteamMatchmaking.SetLobbyData(_currentLobby, KEY_LOCKED, _pendingLocked ? "1" : "0");
            SteamMatchmaking.SetLobbyData(_currentLobby, KEY_PLAYING, "0");

            // 로비 생성은 비동기라, 그 사이 받아 둔 자리 현황을 여기서 처음 올린다.
            ApplyOccupancy();
            TryPublishPingLocation();

            Debug.Log($"[SteamRoom] 로비 생성됨 — lobby:{_currentLobby} kind:{_pendingAdvert.Kind.ToKey()} " +
                      (serverRoom ? $"room:{_pendingAdvert.RoomId}" : $"host:{hostId}") + $" ver:{lk_BuildVersion.Current}");
        }

        private int _occupancyPlayers = -1;
        private int _occupancySlots = -1;
        private string _occupancyMap;

        public void UpdateOccupancy(int activePlayers, int mapSlots, string mapId)
        {
            mapId = mapId ?? string.Empty;
            if (activePlayers == _occupancyPlayers && mapSlots == _occupancySlots
                && string.Equals(mapId, _occupancyMap, StringComparison.Ordinal)) return;   // 같은 값이면 스팀 호출 생략
            _occupancyPlayers = activePlayers;
            _occupancySlots = mapSlots;
            _occupancyMap = mapId;
            ApplyOccupancy();
        }

        private void ApplyOccupancy()
        {
            if (_currentLobby == CSteamID.Nil || _occupancySlots < 0) return;
            SteamMatchmaking.SetLobbyData(_currentLobby, KEY_PLAYERS, _occupancyPlayers.ToString());
            SteamMatchmaking.SetLobbyData(_currentLobby, KEY_SLOTS, _occupancySlots.ToString());
            // 표시 이름이 아니라 id 를 올린다 — 보는 쪽이 자기 언어로 바꾼다 (H3-ROOMUI)
            SteamMatchmaking.SetLobbyData(_currentLobby, KEY_MAP, _occupancyMap ?? string.Empty);
        }

        public void SetPlaying(bool playing)
        {
            if (_currentLobby == CSteamID.Nil) return;
            // 데이터는 소유자만 쓸 수 있다 — 참가자로 들어간 로비면 건드리지 않는다.
            if (SteamMatchmaking.GetLobbyOwner(_currentLobby) != SteamUser.GetSteamID()) return;

            SteamMatchmaking.SetLobbyData(_currentLobby, KEY_PLAYING, playing ? "1" : "0");
            Debug.Log($"[SteamRoom] 방 상태 — {(playing ? "게임 중" : "대기")} lobby:{_currentLobby}");
        }

        private static int ReadInt(CSteamID lobby, string key)
            => int.TryParse(SteamMatchmaking.GetLobbyData(lobby, key), out int v) ? v : 0;

        // ──────────────────────────────────────────────────────────────
        // 핑 — 호스트는 자기 위치를 올리고, 참가자는 그 위치와 내 위치로 추정한다
        // ──────────────────────────────────────────────────────────────

        /// <summary>호스트: 내 핑 위치를 로비 데이터에 올린다. 측정 전이면 다음 릴레이 콜백에서 다시 시도된다.</summary>
        private void TryPublishPingLocation()
        {
            if (_currentLobby == CSteamID.Nil || _pingLocationPublished) return;
            // 참가자로 들어간 로비에는 쓰지 않는다 — 데이터는 소유자만 쓸 수 있다.
            if (SteamMatchmaking.GetLobbyOwner(_currentLobby) != SteamUser.GetSteamID()) return;
            // 서버 방은 방장 위치가 아니라 서버 위치가 핑을 정한다 — 방장 위치를 올리면 틀린 핑이 보인다(D12: 목록엔 '서버' 표시)
            if (SteamMatchmaking.GetLobbyData(_currentLobby, KEY_KIND) == lk_RoomConnectionKind.Server.ToKey()) return;

            if (SteamNetworkingUtils.GetLocalPingLocation(out var location) < 0f) return;   // 아직 측정 중

            SteamNetworkingUtils.ConvertPingLocationToString(ref location, out string text,
                Constants.k_cchMaxSteamNetworkingPingLocationString);
            if (string.IsNullOrEmpty(text)) return;

            SteamMatchmaking.SetLobbyData(_currentLobby, KEY_PING_LOC, text);
            _pingLocationPublished = true;
        }

        /// <summary>참가자: 호스트 위치 문자열로 핑을 추정한다. 모르면 <see cref="lk_RoomInfo.PING_UNKNOWN"/>.</summary>
        private static int EstimatePing(CSteamID lobby)
        {
            string text = SteamMatchmaking.GetLobbyData(lobby, KEY_PING_LOC);
            if (string.IsNullOrEmpty(text)) return lk_RoomInfo.PING_UNKNOWN;   // 핑 위치를 안 올리는 이전 버전 호스트
            if (!SteamNetworkingUtils.ParsePingLocationString(text, out var remote)) return lk_RoomInfo.PING_UNKNOWN;

            // 음수 = 실패(-1) 또는 내 위치 측정이 덜 끝남(-2)
            int ms = SteamNetworkingUtils.EstimatePingTimeFromLocalHost(ref remote);
            return ms >= 0 ? Mathf.Max(1, ms) : lk_RoomInfo.PING_UNKNOWN;
        }

        private void OnRelayNetworkStatus(SteamRelayNetworkStatus_t cb)
        {
            if (cb.m_eAvail != ESteamNetworkingAvailability.k_ESteamNetworkingAvailability_Current) return;

            TryPublishPingLocation();

            // 내 측정이 목록보다 늦게 끝났으면 핑 칸이 비어 있다 — 받은 목록으로 다시 계산해 채운다.
            bool changed = false;
            for (int i = 0; i < _rooms.Count; i++)
            {
                if (_rooms[i].HasPing) continue;
                var room = _rooms[i];
                room.PingMs = EstimatePing(new CSteamID(room.RoomId));
                if (!room.HasPing) continue;
                _rooms[i] = room;
                changed = true;
            }
            if (changed) RoomListUpdated?.Invoke();
        }

        public void LeaveRoom()
        {
            _attachLobby = CSteamID.Nil;   // 멤버 입장 응답이 아직이면 — 도착하면 바로 나온다(OnLobbyAttached)
            if (_currentLobby == CSteamID.Nil) return;

            SteamMatchmaking.LeaveLobby(_currentLobby);
            Debug.Log($"[SteamRoom] 로비 나감 — {_currentLobby}");
            _currentLobby = CSteamID.Nil;
            _occupancyPlayers = _occupancySlots = -1;   // 다음 방에 이전 방 현황이 실리지 않게
            _occupancyMap = null;
            _pingLocationPublished = false;
            _pendingAdvert = default;
        }

        // ──────────────────────────────────────────────────────────────
        // 서버 방 멤버 유지 (D12 · H3-DSf 전제, 11-25)
        //   서버 방은 게임이 서버에 있어 방장이 나가도 판이 이어진다. 참가자가 로비 멤버로 남아 있어야
        //   스팀이 남은 사람에게 소유권을 넘겨 방이 목록에 남고, 서버 장애 때 로비 소유자가 새 호스트가 될 수 있다.
        //   P2P 방은 해당 없음 — 호스트가 사라지면 판도 끝나므로 참가자가 남으면 유령 방이 된다(H3-ROOMLIVE).
        // ──────────────────────────────────────────────────────────────

        public void AttachToRoom(ulong roomId)
        {
            if (!IsAvailable || roomId == 0) return;
            var lobby = new CSteamID(roomId);
            if (_currentLobby == lobby) return;   // 초대로 들어와 이미 멤버
            if (_currentLobby != CSteamID.Nil) LeaveRoom();

            _attachLobby = lobby;
            _lobbyAttach.Set(SteamMatchmaking.JoinLobby(lobby));
        }

        private void OnLobbyAttached(LobbyEnter_t cb, bool ioFailure)
        {
            var lobby = new CSteamID(cb.m_ulSteamIDLobby);
            bool ok = !ioFailure && cb.m_EChatRoomEnterResponse == (uint)EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess;
            if (!ok)
            {
                // 게임 접속에는 영향 없다 — 방장이 나가면 방이 목록에서 빠질 수 있다는 것뿐(소유권 넘길 멤버가 줄어듦)
                lk_DebugLogger.LogWarning(lk_LogCat.Network,
                    $"[SteamRoom] 서버 방 로비 멤버 입장 실패 — lobby:{lobby} " +
                    (ioFailure ? "IOFailure" : ((EChatRoomEnterResponse)cb.m_EChatRoomEnterResponse).ToString()));
                if (_attachLobby == lobby) _attachLobby = CSteamID.Nil;
                return;
            }
            if (_attachLobby != lobby)
            {
                // 응답을 기다리는 사이 방을 나갔다 — 남아 있으면 아무도 안 쓰는 멤버가 된다
                SteamMatchmaking.LeaveLobby(lobby);
                return;
            }
            _attachLobby = CSteamID.Nil;
            _currentLobby = lobby;
            lk_DebugLogger.Log(lk_LogCat.Network,
                $"[SteamRoom] 서버 방 로비 멤버로 입장 — lobby:{lobby} 멤버 {SteamMatchmaking.GetNumLobbyMembers(lobby)}");
        }

        private void OnLobbyMemberChanged(LobbyChatUpdate_t cb)
        {
            if (_currentLobby == CSteamID.Nil || cb.m_ulSteamIDLobby != _currentLobby.m_SteamID) return;
            uint change = cb.m_rgfChatMemberStateChange;
            string what = (change & (uint)EChatMemberStateChange.k_EChatMemberStateChangeEntered) != 0 ? "들어옴" : "나감";
            lk_DebugLogger.Log(lk_LogCat.Network,
                $"[SteamRoom] 로비 멤버 {what} — 남은 {SteamMatchmaking.GetNumLobbyMembers(_currentLobby)}명 · 소유자 {(IsRoomOwner ? "나" : "다른 사람")} lobby:{_currentLobby}");
        }

        public void ShowInviteDialog()
        {
            if (!CanInvite)
            {
                Debug.LogWarning("[SteamRoom] 초대할 로비가 없다 — 방을 먼저 열어야 한다");
                return;
            }

            SteamFriends.ActivateGameOverlayInviteDialog(_currentLobby);
        }

        // ──────────────────────────────────────────────────────────────
        // 방 목록
        // ──────────────────────────────────────────────────────────────

        public void RefreshRoomList()
        {
            if (!IsAvailable || IsRefreshing) return;

            IsRefreshing = true;
            _refreshDeadline = Time.unscaledTime + REFRESH_TIMEOUT_SEC;

            // 🔑 태그 필터가 없으면 같은 App ID 의 모든 로비가 섞여 들어온다.
            SteamMatchmaking.AddRequestLobbyListStringFilter(
                KEY_TAG, TAG_VALUE, ELobbyComparison.k_ELobbyComparisonEqual);
            SteamMatchmaking.AddRequestLobbyListResultCountFilter(MAX_RESULTS);
            // 🔑 지정하지 않으면 스팀 기본값(가까운 지역만)이 걸려 먼 방은 목록에 아예 안 온다.
            //   전 세계를 받고, 멀다는 건 핑 칸으로 보여 준다. 결과는 스팀이 가까운 순으로 준다.
            SteamMatchmaking.AddRequestLobbyListDistanceFilter(ELobbyDistanceFilter.k_ELobbyDistanceFilterWorldwide);

            var call = SteamMatchmaking.RequestLobbyList();
            _lobbyMatchList.Set(call);
        }

        private void OnLobbyMatchList(LobbyMatchList_t cb, bool ioFailure)
        {
            IsRefreshing = false;
            _rooms.Clear();

            if (ioFailure)
            {
                Debug.LogError("[SteamRoom] 방 목록 조회 실패 (IOFailure)");
                RoomListUpdated?.Invoke();
                return;
            }

            int count = (int)cb.m_nLobbiesMatching;
            for (int i = 0; i < count; i++)
            {
                var lobby = SteamMatchmaking.GetLobbyByIndex(i);

                // 🔑 빈 로비를 거른다 — 호스트가 크래시로 죽으면
                //   스팀이 로비를 치우기까지 잠시 틈이 생긴다.
                //   그 사이 목록에 남으면 <b>들어갈 수 없는 방</b>이 보인다.
                int memberCount = SteamMatchmaking.GetNumLobbyMembers(lobby);
                if (memberCount <= 0) continue;

                // 붙을 방법이 없는 방(호스트 SteamID 도, 관리자 주소도 없음)은 뺀다.
                if (!TryReadRoom(lobby, out var room)) continue;
                room.MemberCount = memberCount;
                _rooms.Add(room);
            }

            Debug.Log($"[SteamRoom] 방 목록 {_rooms.Count}개 (조회 {count}개)");
            RoomListUpdated?.Invoke();
        }

        // ──────────────────────────────────────────────────────────────
        // 외부 참가 요청 — 오버레이 초대 · +connect_lobby
        // ──────────────────────────────────────────────────────────────

        private void OnGameLobbyJoinRequested(GameLobbyJoinRequested_t cb)
        {
            Debug.Log($"[SteamRoom] 오버레이 참가 요청 — lobby:{cb.m_steamIDLobby}");
            EnterLobbyThenJoin(cb.m_steamIDLobby);
        }

        /// <summary>
        /// 게임이 <b>꺼져 있을 때</b> 초대를 수락하면 스팀이 <c>+connect_lobby &lt;id&gt;</c> 로 실행한다.
        /// 콜백이 아니라 커맨드라인으로 오므로 부팅 시 따로 읽어야 한다.
        ///
        /// <para>🔑 이걸 빼먹으면 <b>"게임이 켜져 있을 때만 초대가 먹는" 절반짜리</b>가 된다.</para>
        /// </summary>
        public void ProcessCommandLineInvite()
        {
            if (!IsAvailable) return;

            string[] args;
            try { args = Environment.GetCommandLineArgs(); }
            catch (Exception) { return; }

            for (int i = 0; i < args.Length - 1; i++)
            {
                if (!string.Equals(args[i], "+connect_lobby", StringComparison.OrdinalIgnoreCase)) continue;
                if (!ulong.TryParse(args[i + 1], out ulong lobbyId) || lobbyId == 0) continue;

                Debug.Log($"[SteamRoom] 커맨드라인 초대 — lobby:{lobbyId}");
                EnterLobbyThenJoin(new CSteamID(lobbyId));
                return;
            }
        }

        /// <summary>
        /// 로비에 먼저 들어간 뒤 호스트 SteamID 를 읽는다.
        ///
        /// <para>🔑 <b>목록을 거치지 않은 로비는 데이터가 아직 로컬에 없다.</b>
        /// 초대로 온 로비 ID 만으로는 <c>GetLobbyData</c> 가 빈 문자열을 준다 —
        /// <c>JoinLobby</c> 로 입장해야 데이터가 내려온다.</para>
        /// </summary>
        private void EnterLobbyThenJoin(CSteamID lobby)
        {
            var call = SteamMatchmaking.JoinLobby(lobby);
            _lobbyEnter.Set(call);
        }

        private void OnLobbyEnter(LobbyEnter_t cb, bool ioFailure)
        {
            if (ioFailure)
            {
                Debug.LogError("[SteamRoom] 로비 입장 실패 (IOFailure)");
                return;
            }

            var lobby = new CSteamID(cb.m_ulSteamIDLobby);
            _currentLobby = lobby;

            // 🔑 호스트는 판 동안 로비를 열어 두므로, 스팀 친구 목록의 '게임 참가' 로 진행 중인 방에 들어올 수 있다.
            //    참가 쪽 UI 가 IsPlaying 을 보고 접속하지 않는다 (H3-ROOMLIVE).
            if (!TryReadRoom(lobby, out var room))
            {
                Debug.LogError($"[SteamRoom] 로비에 호스트 SteamID 도 관리자 주소도 없다 — lobby:{lobby}");
                return;
            }
            room.MemberCount = SteamMatchmaking.GetNumLobbyMembers(lobby);

            Debug.Log($"[SteamRoom] 로비 입장 — kind:{room.Kind.ToKey()} " +
                      (room.IsServerRoom ? $"room:{room.ServerRoomId}" : $"host:{room.JoinAddress}:{room.Port}") + $" ver:{room.GameVersion}");
            JoinRequested?.Invoke(room);
        }

        /// <summary>
        /// 로비 데이터 → 방 한 줄. 목록 조회 · 초대(로비 입장) 두 경로가 같이 쓴다.
        /// 붙을 방법이 없으면(P2P 인데 호스트 SteamID 없음 · 서버 방인데 관리자 주소나 방 ID 없음) 거짓.
        /// </summary>
        private static bool TryReadRoom(CSteamID lobby, out lk_RoomInfo room)
        {
            var kind = lk_RoomConnectionKindExt.FromKey(SteamMatchmaking.GetLobbyData(lobby, KEY_KIND));
            string hostId = SteamMatchmaking.GetLobbyData(lobby, KEY_HOST_STEAMID);
            string alloc = SteamMatchmaking.GetLobbyData(lobby, KEY_ALLOC);
            string serverRoom = SteamMatchmaking.GetLobbyData(lobby, KEY_SERVER_ROOM);
            bool isServer = kind == lk_RoomConnectionKind.Server;

            room = default;
            if (isServer ? (string.IsNullOrEmpty(alloc) || string.IsNullOrEmpty(serverRoom)) : string.IsNullOrEmpty(hostId))
                return false;

            int.TryParse(SteamMatchmaking.GetLobbyData(lobby, KEY_PORT), out int port);
            room = new lk_RoomInfo
            {
                RoomId        = lobby.m_SteamID,
                RoomName      = SteamMatchmaking.GetLobbyData(lobby, KEY_ROOM_NAME),
                JoinAddress   = isServer ? string.Empty : hostId,
                Port          = isServer ? 0 : port,
                MaxMembers    = SteamMatchmaking.GetLobbyMemberLimit(lobby),
                GameVersion   = SteamMatchmaking.GetLobbyData(lobby, KEY_VERSION),
                ActivePlayers = ReadInt(lobby, KEY_PLAYERS),
                MapSlots      = ReadInt(lobby, KEY_SLOTS),
                PingMs        = isServer ? lk_RoomInfo.PING_UNKNOWN : EstimatePing(lobby),
                HasPassword   = SteamMatchmaking.GetLobbyData(lobby, KEY_LOCKED) == "1",
                MapId         = SteamMatchmaking.GetLobbyData(lobby, KEY_MAP),
                IsPlaying     = SteamMatchmaking.GetLobbyData(lobby, KEY_PLAYING) == "1",
                Kind          = kind,
                AllocatorUrl  = isServer ? alloc : string.Empty,
                ServerRoomId  = isServer ? serverRoom : string.Empty,
            };
            return true;
        }

        // ──────────────────────────────────────────────────────────────

        public void Dispose()
        {
            LeaveRoom();

            _lobbyCreated?.Dispose();
            _lobbyMatchList?.Dispose();
            _lobbyEnter?.Dispose();
            _lobbyAttach?.Dispose();
            _joinRequested?.Dispose();
            _relayStatus?.Dispose();
            _memberChanged?.Dispose();

            _lobbyCreated = null;
            _lobbyMatchList = null;
            _lobbyEnter = null;
            _lobbyAttach = null;
            _joinRequested = null;
            _relayStatus = null;
            _memberChanged = null;
        }
    }
}
