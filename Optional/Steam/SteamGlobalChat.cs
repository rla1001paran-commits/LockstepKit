using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using Steamworks;
using LockstepKit.Core;
using LockstepKit.Optional.Steam;

namespace LockstepKit.Optional.Steam
{
    /// <summary>
    /// 로비 전체 채팅 — 스팀 <b>보이지 않는 로비</b> 하나를 채널로 쓴다 (<see cref="Ilk_GlobalChat"/> 구현, H3-ROOMUI).
    ///
    /// <para>── 왜 스팀 로비인가 ──────────────────────────────────────────
    /// 방 밖에는 메시지를 모아 줄 방장이 없다. 스팀 로비 채팅(<c>SendLobbyChatMsg</c>)이 그 일을 대신해서
    /// <b>별도 채팅 서버 없이</b> 접속자끼리 대화할 수 있다. 마지막 사람이 나가면 스팀이 로비를 지운다.</para>
    ///
    /// <para>── 채널 고르기 ─────────────────────────────────────────────
    /// 태그(<see cref="KEY_TAG"/>)가 붙은 로비 중 <b>자리 있는 곳</b>에 들어가고, 없으면 새로 만든다(정원 <see cref="Capacity"/>).
    /// 둘이 동시에 만들면 채널이 둘로 갈린다 → 혼자 남은 채널은 주기적으로 다른 채널을 찾아 옮긴다(<see cref="MergeCheckInterval"/>).</para>
    ///
    /// <para>🔑 <b>보이지 않는 로비(Invisible)</b> 로 만든다 — 친구 목록에 '참가' 가 뜨지 않고,
    /// 스팀 규칙상 일반 로비(방) 1개와 동시에 들어가 있을 수 있다. 방 목록 조회는 다른 태그(lk_match)로 거르므로 섞이지 않는다.</para>
    ///
    /// <para>🔑 <b>보낸 줄은 스팀이 나에게도 되돌려 준다</b>(<c>LobbyChatMsg_t</c>). 그래서 보낼 때 화면에 먼저 그리지 않는다 — 두 번 뜬다.</para>
    ///
    /// <para>⚠️ <b>미검증 코드다 (2026-11-12).</b> 스팀 계정 2개(PC 2대)가 있어야 실행 검증이 된다.</para>
    /// </summary>
    public sealed class lk_SteamGlobalChat : Ilk_GlobalChat
    {
        private const string KEY_TAG = "lk_tag";
        private const string TAG_VALUE = "lk_chat";
        /// <summary>메시지 형식 버전. 바꾸면 옛 클라와 채널이 갈린다 — 형식이 실제로 바뀔 때만 올린다.</summary>
        private const string KEY_FORMAT = "lk_chatfmt";
        private const byte FORMAT_VERSION = 1;
        private const string MEMBER_NAME = "lk_name";

        /// <summary>채널 정원. 스팀 상한은 250 — 여유를 둔다.</summary>
        private const int Capacity = 200;

        /// <summary>혼자 남은 채널이 다른 채널을 찾아보는 간격(초).</summary>
        private const float MergeCheckInterval = 30f;

        /// <summary>같은 사람의 연속 발신 최소 간격(초). 보내는 쪽 + 받는 쪽 둘 다 본다 (방 채팅과 같은 값).</summary>
        private const float MinSendInterval = 0.35f;

        private const int MaxPacket = 1024;

        private CSteamID _lobby = CSteamID.Nil;
        private bool _joining;
        private bool _searchingForMerge;
        private string _displayName = string.Empty;
        private float _nextMergeCheck;
        private float _lastSendTime = -999f;

        private readonly Dictionary<ulong, float> _lastReceiveTime = new Dictionary<ulong, float>(32);
        private readonly StringBuilder _sanitizeBuffer = new StringBuilder(lk_ChatText.MaxMessageLength + 16);
        private readonly byte[] _receiveBuffer = new byte[4096];

        private readonly CallResult<LobbyMatchList_t> _matchList;
        private readonly CallResult<LobbyCreated_t> _created;
        private readonly CallResult<LobbyEnter_t> _entered;
        private readonly Callback<LobbyChatMsg_t> _chatMsg;
        private readonly Callback<LobbyChatUpdate_t> _chatUpdate;

        public event Action<lk_GlobalChatLine> MessageReceived;
        public event Action StateChanged;

        public lk_SteamGlobalChat()
        {
            _matchList = CallResult<LobbyMatchList_t>.Create(OnMatchList);
            _created = CallResult<LobbyCreated_t>.Create(OnCreated);
            _entered = CallResult<LobbyEnter_t>.Create(OnEntered);
            _chatMsg = Callback<LobbyChatMsg_t>.Create(OnChatMsg);
            _chatUpdate = Callback<LobbyChatUpdate_t>.Create(OnChatUpdate);
        }

        public bool IsAvailable => lk_SteamManager.IsInitialized;
        public bool IsJoined => _lobby != CSteamID.Nil;
        public bool IsJoining => _joining;
        public int MemberCount => IsJoined ? SteamMatchmaking.GetNumLobbyMembers(_lobby) : 0;

        // ─────────────────────────────── 들어가기 ───────────────────────────────

        public void Join(string displayName)
        {
            _displayName = displayName ?? string.Empty;
            if (!IsAvailable || IsJoined || _joining) return;

            _joining = true;
            _searchingForMerge = false;
            RequestChannels();
            StateChanged?.Invoke();
        }

        /// <summary>태그 · 형식이 맞고 자리 있는 채팅 로비를 찾는다.</summary>
        private void RequestChannels()
        {
            // 🔑 필터는 '다음 RequestLobbyList 한 번' 에만 걸린다 — 방 목록 조회와 섞이지 않게 바로 이어서 부른다.
            SteamMatchmaking.AddRequestLobbyListStringFilter(KEY_TAG, TAG_VALUE, ELobbyComparison.k_ELobbyComparisonEqual);
            SteamMatchmaking.AddRequestLobbyListStringFilter(KEY_FORMAT, FORMAT_VERSION.ToString(), ELobbyComparison.k_ELobbyComparisonEqual);
            SteamMatchmaking.AddRequestLobbyListFilterSlotsAvailable(1);
            SteamMatchmaking.AddRequestLobbyListDistanceFilter(ELobbyDistanceFilter.k_ELobbyDistanceFilterWorldwide);
            SteamMatchmaking.AddRequestLobbyListResultCountFilter(10);
            _matchList.Set(SteamMatchmaking.RequestLobbyList());
        }

        private void OnMatchList(LobbyMatchList_t cb, bool ioFailure)
        {
            if (_searchingForMerge)
            {
                _searchingForMerge = false;
                TryMergeInto(ioFailure ? 0 : (int)cb.m_nLobbiesMatching);
                return;
            }

            if (!_joining) return;   // 그사이 나가기를 눌렀다

            // 사람이 가장 많은 채널로 — 갈라진 채널이 자연히 하나로 모인다
            CSteamID best = CSteamID.Nil;
            int bestCount = -1;
            int count = ioFailure ? 0 : (int)cb.m_nLobbiesMatching;
            for (int i = 0; i < count; i++)
            {
                var lobby = SteamMatchmaking.GetLobbyByIndex(i);
                int members = SteamMatchmaking.GetNumLobbyMembers(lobby);
                if (members > bestCount) { best = lobby; bestCount = members; }
            }

            if (best != CSteamID.Nil)
            {
                lk_DebugLogger.Log(lk_LogCat.Network, $"[GlobalChat] 채널 입장 시도 — {best} ({bestCount}명)");
                _entered.Set(SteamMatchmaking.JoinLobby(best));
            }
            else
            {
                lk_DebugLogger.Log(lk_LogCat.Network, "[GlobalChat] 열린 채널 없음 — 새로 만든다");
                _created.Set(SteamMatchmaking.CreateLobby(ELobbyType.k_ELobbyTypeInvisible, Capacity));
            }
        }

        private void OnCreated(LobbyCreated_t cb, bool ioFailure)
        {
            if (ioFailure || cb.m_eResult != EResult.k_EResultOK)
            {
                Fail($"채널 만들기 실패 ({(ioFailure ? "IOFailure" : cb.m_eResult.ToString())})");
                return;
            }

            var lobby = new CSteamID(cb.m_ulSteamIDLobby);
            SteamMatchmaking.SetLobbyData(lobby, KEY_TAG, TAG_VALUE);
            SteamMatchmaking.SetLobbyData(lobby, KEY_FORMAT, FORMAT_VERSION.ToString());

            if (!_joining)
            {
                // 만드는 사이 나가기를 눌렀다 — 만든 로비에서 바로 나온다(유령 채널 방지)
                SteamMatchmaking.LeaveLobby(lobby);
                return;
            }

            Entered(lobby);
        }

        private void OnEntered(LobbyEnter_t cb, bool ioFailure)
        {
            var lobby = new CSteamID(cb.m_ulSteamIDLobby);
            bool ok = !ioFailure && cb.m_EChatRoomEnterResponse == (uint)EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess;

            if (!_joining)
            {
                if (ok) SteamMatchmaking.LeaveLobby(lobby);
                return;
            }

            if (!ok)
            {
                // 조회와 입장 사이에 꽉 찼거나 사라졌다 — 새로 만든다
                lk_DebugLogger.LogWarning(lk_LogCat.Network, $"[GlobalChat] 채널 입장 실패 (응답 {cb.m_EChatRoomEnterResponse}) — 새로 만든다");
                _created.Set(SteamMatchmaking.CreateLobby(ELobbyType.k_ELobbyTypeInvisible, Capacity));
                return;
            }

            Entered(lobby);
        }

        private void Entered(CSteamID lobby)
        {
            _joining = false;
            _lobby = lobby;
            _nextMergeCheck = Time.unscaledTime + MergeCheckInterval;
            SteamMatchmaking.SetLobbyMemberData(_lobby, MEMBER_NAME, _displayName);

            lk_DebugLogger.Log(lk_LogCat.Network, $"[GlobalChat] 채널 입장 — {lobby} ({MemberCount}명)");
            MessageReceived?.Invoke(new lk_GlobalChatLine(string.Empty, lk_Loc.Get("lobby.gchat.joined"), false, true));
            StateChanged?.Invoke();
        }

        private void Fail(string reason)
        {
            _joining = false;
            lk_DebugLogger.LogWarning(lk_LogCat.Network, $"[GlobalChat] {reason}");
            MessageReceived?.Invoke(new lk_GlobalChatLine(string.Empty, lk_Loc.Get("lobby.gchat.failed"), false, true));
            StateChanged?.Invoke();
        }

        // ─────────────────────────────── 채널 합치기 ───────────────────────────────

        /// <summary>혼자 남은 채널이면 가끔 다른 채널을 찾아 옮긴다. 화면이 매 프레임 부른다.</summary>
        public void Tick()
        {
            if (!IsJoined || _searchingForMerge || _joining) return;
            if (Time.unscaledTime < _nextMergeCheck) return;
            _nextMergeCheck = Time.unscaledTime + MergeCheckInterval;
            if (MemberCount > 1) return;

            _searchingForMerge = true;
            RequestChannels();
        }

        private void TryMergeInto(int count)
        {
            if (!IsJoined || MemberCount > 1) return;

            for (int i = 0; i < count; i++)
            {
                var lobby = SteamMatchmaking.GetLobbyByIndex(i);
                if (lobby == _lobby) continue;

                // 상대도 혼자면 ID 가 작은 쪽으로만 옮긴다 — 둘이 동시에 서로에게 옮겨 가는 것을 막는다
                int members = SteamMatchmaking.GetNumLobbyMembers(lobby);
                if (members < 1 || (members == 1 && lobby.m_SteamID > _lobby.m_SteamID)) continue;

                lk_DebugLogger.Log(lk_LogCat.Network, $"[GlobalChat] 혼자 남은 채널 — {lobby} 로 옮긴다");
                SteamMatchmaking.LeaveLobby(_lobby);
                _lobby = CSteamID.Nil;
                _joining = true;
                _entered.Set(SteamMatchmaking.JoinLobby(lobby));
                StateChanged?.Invoke();
                return;
            }
        }

        // ─────────────────────────────── 나가기 · 이름 ───────────────────────────────

        public void SetDisplayName(string displayName)
        {
            _displayName = displayName ?? string.Empty;
            if (IsJoined) SteamMatchmaking.SetLobbyMemberData(_lobby, MEMBER_NAME, _displayName);
        }

        public void Leave()
        {
            bool changed = IsJoined || _joining;
            _joining = false;
            _searchingForMerge = false;

            if (IsJoined)
            {
                // 게임 종료 시 lk_SteamManager.OnDestroy(SteamAPI.Shutdown)가 이 화면의 OnDisable/OnDestroy 보다
                // 먼저 돌 수 있다(파괴 순서 비보장). 그때는 스팀 쪽 로비 세션도 이미 끝났으니 로컬 상태만 비운다.
                if (IsAvailable)
                {
                    SteamMatchmaking.LeaveLobby(_lobby);
                    lk_DebugLogger.Log(lk_LogCat.Network, $"[GlobalChat] 채널 퇴장 — {_lobby}");
                }
                _lobby = CSteamID.Nil;
            }

            _lastReceiveTime.Clear();
            if (changed) StateChanged?.Invoke();
        }

        // ─────────────────────────────── 보내기 · 받기 ───────────────────────────────

        public bool Send(string text)
        {
            if (!IsJoined) return false;

            string clean = lk_ChatText.Sanitize(_sanitizeBuffer, text, maskProfanity: false);   // 가리기는 받는 쪽 — 표시하는 사람의 필터로
            if (clean.Length == 0) return false;

            float now = Time.unscaledTime;
            if (now - _lastSendTime < MinSendInterval) return false;
            _lastSendTime = now;

            int byteCount = Encoding.UTF8.GetByteCount(clean);
            if (byteCount + 1 > MaxPacket) return false;

            var packet = new byte[byteCount + 1];
            packet[0] = FORMAT_VERSION;
            Encoding.UTF8.GetBytes(clean, 0, clean.Length, packet, 1);
            return SteamMatchmaking.SendLobbyChatMsg(_lobby, packet, packet.Length);
        }

        private void OnChatMsg(LobbyChatMsg_t cb)
        {
            if (!IsJoined || cb.m_ulSteamIDLobby != _lobby.m_SteamID) return;
            if ((EChatEntryType)cb.m_eChatEntryType != EChatEntryType.k_EChatEntryTypeChatMsg) return;

            int size = SteamMatchmaking.GetLobbyChatEntry(_lobby, (int)cb.m_iChatID, out CSteamID sender,
                                                         _receiveBuffer, _receiveBuffer.Length, out _);
            if (size < 2 || _receiveBuffer[0] != FORMAT_VERSION) return;

            bool mine = sender == SteamUser.GetSteamID();

            // 받는 쪽 도배 차단 — 보내는 쪽을 고친 클라가 있어도 내 화면은 지킨다
            if (!mine)
            {
                float now = Time.unscaledTime;
                if (_lastReceiveTime.TryGetValue(sender.m_SteamID, out float last) && now - last < MinSendInterval) return;
                _lastReceiveTime[sender.m_SteamID] = now;
            }

            string raw = Encoding.UTF8.GetString(_receiveBuffer, 1, size - 1);
            string text = lk_ChatText.Sanitize(_sanitizeBuffer, raw, maskProfanity: true);
            if (text.Length == 0) return;

            MessageReceived?.Invoke(new lk_GlobalChatLine(GetName(sender), text, mine, false));
        }

        private void OnChatUpdate(LobbyChatUpdate_t cb)
        {
            if (!IsJoined || cb.m_ulSteamIDLobby != _lobby.m_SteamID) return;
            StateChanged?.Invoke();   // 인원 수만 다시 그린다 — 입퇴장 알림 줄은 넣지 않는다(채널이 크면 도배가 된다)
        }

        /// <summary>게임 아이디(멤버 데이터) → 없으면 스팀 이름. 이름도 남이 정한 글자라 태그를 막는다.</summary>
        private string GetName(CSteamID member)
        {
            string name = SteamMatchmaking.GetLobbyMemberData(_lobby, member, MEMBER_NAME);
            if (string.IsNullOrEmpty(name)) name = SteamFriends.GetFriendPersonaName(member);
            name = lk_UserSettings.SanitizePlayerName(name);
            return lk_ChatText.Sanitize(_sanitizeBuffer, name, maskProfanity: true);
        }

        public void Dispose()
        {
            Leave();
            _matchList?.Dispose();
            _created?.Dispose();
            _entered?.Dispose();
            _chatMsg?.Dispose();
            _chatUpdate?.Dispose();
        }
    }
}
