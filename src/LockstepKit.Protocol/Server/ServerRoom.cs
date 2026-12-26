using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using LiteNetLib;
using LiteNetLib.Utils;
using LockstepKit.Core;
using LockstepKit.Protocol;
using LockstepKit.Protocol.Messages;
using LockstepKit.Protocol.Transport;

namespace LockstepKit.Protocol.Server
{
    /// <summary>[H3-DSc] 방 설정 — 서버 실행 인자(방 배정 관리자)가 채운다.</summary>
    public sealed class ServerRoomConfig
    {
        /// <summary>방 비밀번호. 비면 공개 방.</summary>
        public string Password = "";
        /// <summary>
        /// 방의 빌드 버전 기준(<see cref="BuildVersion.Current"/> 형식 — "steam:&lt;빌드ID&gt;" / "dev").
        /// <para>비우면 <b>첫 입장자(방장)의 값</b>이 기준이 된다. 방 배정 관리자는 방장이 보낸 값을 서버 실행 인자로 넣어 채운다(첫 입장 경합 방지).</para>
        /// <para>🔑 서버 자신의 빌드 값과 비교하지 않는다 — 서버는 스팀 depot 으로 배포되지 않아 그 값을 모르고,
        /// 클라 패치마다 서버를 다시 배포하지 않기 위해서다. 서버와의 형식 일치는 <see cref="NetworkConst.ProtocolVersion"/> 이 본다.</para>
        /// </summary>
        public string GameVersion = "";
        /// <summary>맵 정원 초기값. 방장이 스테이지를 고르면 방 설정 요청의 값으로 바뀐다(서버는 스테이지 데이터가 없다 — D8).</summary>
        public int MapSlotCount = NetworkConst.MaxPlayers;
        /// <summary>팀 컬러 칸 수 초기값. 방장이 방 설정 요청에 Unity 쪽 칸 수(<c>PlayerColors.ColorCount</c>)를 실어 바꾼다(L2).</summary>
        public int ColorCount = NetworkConst.MaxPlayers;
        /// <summary>
        /// [개발] 방장이 보낸 시드를 그대로 쓴다 — 야간 자동 테스트 재현용(<c>-devseed</c>).
        /// 끄면(기본) 서버가 시드를 새로 정한다: 방장이 유리한 시드를 고를 수 없게.
        /// </summary>
        public bool AllowClientSeed;
        /// <summary>
        /// 방장으로 정해 둔 참가자 이름(<c>-mastername</c>). 비면 첫 입장자가 방장이다.
        /// <para>정해 두면 그 사람이 들어올 때까지 아무에게도 방장 표시를 붙이지 않는다 — 접속 순서 경합 방지
        /// (2026-11-24 L1 시험: 방장 · 클라 프로세스가 같은 순간 접속해 클라가 방장이 됐다).
        /// 방 배정 관리자(M2)는 방을 만든 사람을 이 자리에 넣는다 — 그때 이름 대신 스팀 ID 로 바꾼다.</para>
        /// </summary>
        public string ReservedMasterName = "";

        // ── 입장 토큰 (H3-DSb · D11, 2026-11-25) — 방 배정 관리자가 띄운 서버만 켠다 ──
        /// <summary>방 비밀값. null 이면 토큰을 요구하지 않는다(P2P 호스트 · 직접 띄운 서버 · 야간 자동 테스트).</summary>
        public byte[] JoinSecret;
        /// <summary>이 방의 ID — 토큰이 다른 방 것이면 거절한다.</summary>
        public string RoomId = "";
        /// <summary>방장으로 정해 둔 Steam ID(관리자가 확인한 방 만든 사람). 토큰 방에서는 <see cref="ReservedMasterName"/> 대신 이것을 본다.</summary>
        public string ReservedMasterSteamId = "";

        /// <summary>게임 진행 중 재접속(이탈 슬롯 복귀) 및 중도 관전 입장을 허용할지 여부. 기본 false.</summary>
        public bool AllowInGameLateJoin;
        /// <summary>해시 불일치 감지 시 방장에게 권위 스냅샷 복구를 자동 요청하는 단계적 Desync 복구 활성화 여부. 기본 true.</summary>
        public bool EnableGradedDesyncRecovery = true;
    }

    /// <summary>
    /// [H3-DSc] 중계 전용 서버의 방 하나 — <b>게임을 돌리지 않는다</b> (sim · 화면 · 소리 없음, PlayerId 없음).
    ///
    /// <para><b>로비</b>: 입장(진행 중 거절 · 프로토콜 · 빌드 버전 · 비밀번호 · 닉네임 금칙어 · 접속 상한 · 정원 초과는 관전) ·
    /// 명부 · 준비 · 팀/관전/색 · 이탈. 규칙은 P2P 호스트(<c>NetworkSession</c>)와 같다.</para>
    /// <para><b>방장</b>(L1): 첫 입장자. <see cref="PlayerInfo.IsHost"/> 표시를 붙인다 — 클라 코드는 이 표시를
    /// '호스트 자리'로 읽는다(준비 검사 제외 · 전원 관전 판의 유일 입력 공급자). 방장이 로비에서 나가면 다음 입장자에게 넘긴다(D3).
    /// 방장 요청: 방 설정(스테이지 · 배속 · 맵 정원 · 색 칸 수) · AI 슬롯 추가 · 자리 편집(AI 삭제 · 팀 · 난이도 · 색 · 관전 지정, L2) · 게임 시작.</para>
    /// <para><b>게임 시작</b>(D8 A안): 방장이 호스트와 같은 함수로 만든 시작 메시지를 받아 명부를 대조하고 시드를 정해 방장 포함 전원에게 보낸다.</para>
    /// <para><b>게임 중</b>: 틱 입력 · 상태 해시 · desync 상세 리포트를 보낸 사람 빼고 전원에게 넘긴다(내용 해석 없음 — 시뮬 변경과 무관).
    /// 상태 해시는 틱별로 모아 간이 비교 → 어긋나면 desync 알림(2-4 최소판).</para>
    /// <para><b>채팅</b>(L2): P2P 호스트 <c>ChatService.RouteAsHost</c> 와 같은 규칙 — 보낸 사람은 접속으로 확인 · 도배 차단 · 비속어 가림 ·
    /// 전체 / 팀(관전자는 관전자끼리) / 귓속말(못 꽂으면 보낸 사람에게 실패 알림).</para>
    /// <para><b>접속 정리</b>(H3-DSb 2026-11-25, <see cref="Update"/>): 10초 안에 입장 못 한 접속 · 거절 후 3초 남은 접속을 끊는다 ·
    /// 같은 주소의 입장 전 접속 4개 초과 즉시 끊음 · 비밀번호 5회 틀리면 그 주소 60초 잠금 · 접속당 오류 로그 5개까지.
    /// 끊는 기능은 <see cref="IPeerControl"/>(LiteNetLib 전송)만 있다 — 스팀 P2P 경로와 무관.</para>
    /// <para>아직 없는 것: 스팀 인증(3-1).</para>
    ///
    /// <para>설계: 공용 어셈블리(Unity 참조 없음)에 둔다 — 데디 서버와 P2P 호스트가 같은 방 로직을 쓰게 하려는 것이다
    /// (계획 문서 §9.2 '서버 로직 두 벌 금지').</para>
    ///
    /// ⚠️ 스레드 — 전송 계층 <c>Poll()</c> 을 부르는 스레드 하나에서만 쓴다. 잠금 없음.
    /// </summary>
    public sealed class ServerRoom
    {
        public enum RoomState { Lobby, InGame }

        /// <summary>호스트 쪽과 같은 값 — 참가자 첫 PlayerId. 0 은 P2P 호스트 자리라 서버는 쓰지 않는다.</summary>
        private const int FirstPlayerId = 1;
        /// <summary>호스트 쪽 <c>NetworkSession.MaxTeams</c> 와 같은 값.</summary>
        private const int MaxTeams = 8;
        /// <summary>활성 진영 — 호스트 쪽 <c>NetworkSession.ActiveFactions</c>(조선만)와 같은 값. 0 = Joseon.</summary>
        private const int DefaultFaction = 0;
        /// <summary>AI 이름 길이 상한 — 방장이 보내는 표시 이름.</summary>
        private const int MaxAiNameLength = 32;
        /// <summary>desync 알림을 보내는 횟수 상한 — 한 번 갈리면 매 틱 갈리므로 몇 번이면 충분하다.</summary>
        private const int MaxDesyncNotices = 10;
        /// <summary>해시 모음을 기다리는 최대 틱 차 — 그보다 오래된 미완성 묶음은 버린다(나간 사람 등).</summary>
        private const int HashTallyWindowTicks = 600;
        /// <summary>같은 사람 채팅 최소 간격(초) — 클라 <c>ChatService.MinSendInterval</c> 과 같은 값.</summary>
        private const double ChatMinIntervalSec = 0.35;
        /// <summary>관전자 팀 채팅 채널 — 클라 <c>ChatService.ObserverChannel</c> 과 같은 값(실제 팀 0~7 과 겹치지 않게).</summary>
        private const int ObserverChatChannel = -100;

        // ── 접속 정리 (H3-DSb 2026-11-25) — 인터넷에 열었을 때 자리 점유 · 비밀번호 대입 · 로그 폭주를 막는다 ──
        /// <summary>접속하고 이 시간 안에 입장(참가 요청 통과)하지 못하면 끊는다. 정상 클라는 접속 직후 바로 요청을 보낸다.</summary>
        private const double JoinTimeoutSec = 10;
        /// <summary>입장 거절 후 끊기까지 기다리는 시간 — 거절 응답(사유 · 비밀번호 창 띄우기)이 먼저 도착하게. 정상 클라는 그 전에 스스로 끊는다.</summary>
        private const double RejectKickDelaySec = 3;
        /// <summary>같은 주소에서 동시에 '입장 전' 상태로 있을 수 있는 접속 수. PC방처럼 한 IP 에서 여럿이 들어와도 입장 전 상태는 1초도 안 걸린다.</summary>
        private const int MaxPendingPerAddress = 4;
        /// <summary>같은 주소의 비밀번호 틀림 허용 횟수 — 이 시간(<see cref="PasswordLockoutSec"/>) 안에 넘으면 그 시간만큼 잠근다.</summary>
        private const int MaxPasswordFailuresPerAddress = 5;
        private const double PasswordLockoutSec = 60;
        /// <summary>접속 하나당 남기는 오류 로그 상한 — 넘으면 생략한다(입장 전 접속이면 끊는다).</summary>
        private const int MaxErrorLogsPerPeer = 5;

        // ── 묶음 전송 · 대기열 상한 (H3-DSe 2026-11-25) — 접속 12명 · 8배속 부하 시험에서 서버 대기열 · 메모리가 끝없이 늘었다 ──
        /// <summary>틱 입력 · 상태 해시를 모았다가 받는 사람별 묶음으로 내보내는 간격. LiteNetLib 송신 주기(15ms)보다 짧게 — 지연을 거의 더하지 않는다.</summary>
        private const double RelayFlushSec = 0.010;
        /// <summary>묶음 한 개 상한(바이트) — 넘으면 나눠 보낸다(조각 전송을 피하려고 한 패킷 안에 들게).</summary>
        private const int MaxBundleBytes = 1000;
        /// <summary>
        /// 한 접속 앞으로 쌓인 '확인 응답 못 받은' 신뢰 패킷 상한 — 넘으면 그 접속을 끊는다.
        /// 묶음 전송 뒤 정상 판은 접속당 수십 개 안팎이다(초당 묶음 100개 꼴 × 왕복 시간). 3000 = 8배속에서도 약 30초를 못 받은 상태.
        /// 끊김 판정(10초 무응답)은 응답이 아예 없을 때만 걸려 '느리게 받는' 접속을 못 잡는다 — 그 접속 하나가 서버 메모리를 끝없이 늘리는 것을 막는다.
        /// </summary>
        private const int MaxReliableBacklog = 3000;
        private const double BacklogCheckSec = 1.0;

        private const DeliveryMethod Reliable = DeliveryMethod.ReliableOrdered;

        private readonly ITransport _transport;
        private readonly ServerRoomConfig _config;
        /// <summary>접속을 직접 끊는 기능 — LiteNetLib 전송만 있다. 없으면 접속 정리가 꺼진다(로그 제한은 그대로).</summary>
        private readonly IPeerControl _peerControl;

        private struct PasswordFailures
        {
            public int Count;
            public double WindowStartSec;
            public double LockedUntilSec;
        }

        private readonly Dictionary<int, double> _pendingSince = new Dictionary<int, double>();   // 입장 전 접속 → 접속 시각
        private readonly Dictionary<int, double> _kickAt = new Dictionary<int, double>();         // 끊기로 한 접속 → 끊을 시각
        private readonly Dictionary<int, string> _peerAddress = new Dictionary<int, string>();
        private readonly Dictionary<int, int> _peerErrorLogs = new Dictionary<int, int>();
        private readonly Dictionary<string, PasswordFailures> _passwordFailures = new Dictionary<string, PasswordFailures>();
        /// <summary>토큰 방 — 입장한 사람의 Steam ID (PlayerId → Steam ID). 같은 계정 중복 입장 · 토큰 재사용을 막는다.</summary>
        private readonly Dictionary<int, string> _steamIdOfPlayer = new Dictionary<int, string>();
        private readonly Dictionary<string, PlayerInfo> _disconnectedInGame = new Dictionary<string, PlayerInfo>(StringComparer.Ordinal);
        private readonly DesyncRecoveryLadder _desyncRecovery = new DesyncRecoveryLadder();
        private GameStartMessage _lastGameStart;
        private bool _hasLastGameStart;
        private readonly List<int> _dueCache = new List<int>();

        // PlayerId 순으로 돌게 SortedDictionary — 명부 브로드캐스트 · 색 정리 순서가 실행마다 같다.
        private readonly SortedDictionary<int, PlayerInfo> _players = new SortedDictionary<int, PlayerInfo>();
        private readonly Dictionary<int, int> _peerToPlayer = new Dictionary<int, int>();
        private readonly HashSet<MessageType> _unhandledLogged = new HashSet<MessageType>();
        private int _nextPlayerId = FirstPlayerId;

        /// <summary>방 빌드 버전 기준 — 설정값, 없으면 첫 입장자 값. 방이 빈 로비로 돌아가면 설정값으로 되돌린다.</summary>
        private string _roomVersion;

        // 방장이 정한 로비 설정 (PlayerList 로 전파)
        private int _roomMasterId = -1;
        private string _stageId = "";
        private int _gameSpeed = 1;
        private int _mapSlotCount;
        private int _colorCount;
        // 슬롯 그룹 (2026-11-26) — 방장이 맵에서 계산해 보낸 자리별 참가자(0 유저 선택 · 1 PC · 2 AI) · 팀(-1 유저 선택). null = 그룹 없는 맵
        private int[] _seatControls;
        private int[] _seatTeams;

        // 게임 중 — 틱별 상태 해시 모음
        private readonly SortedDictionary<int, List<KeyValuePair<int, uint>>> _hashTally = new SortedDictionary<int, List<KeyValuePair<int, uint>>>();
        private int _desyncNoticesSent;
        private readonly HashSet<int> _spoofLogged = new HashSet<int>();

        // 게임 중 — 묶음 전송 대기 (보낸 사람 peerId · 길이 · 메시지 원문을 이어 붙인다. 틱마다 할당하지 않는다)
        private readonly NetDataWriter _relayBuf = new NetDataWriter();
        private readonly NetDataWriter _relayItem = new NetDataWriter();
        private readonly NetDataWriter _bundle = new NetDataWriter();
        private int _relayCount;
        private int _bundleCount;
        private double _lastRelayFlushSec;
        private double _lastBacklogCheckSec;

        // 채팅
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly Dictionary<int, double> _lastChatSec = new Dictionary<int, double>();
        private readonly StringBuilder _chatBuffer = new StringBuilder(ChatText.MaxMessageLength + 16);
        /// <summary>판 시작 명부의 팀(PlayerId → TeamId) — 게임 중 팀 채팅 채널. 클라가 명부를 팀 권위로 쓰는 것과 같다.</summary>
        private readonly Dictionary<int, int> _gameTeams = new Dictionary<int, int>();

        public RoomState State { get; private set; } = RoomState.Lobby;
        /// <summary>지금 방의 빌드 버전 기준. 비었으면 아직 아무도 들어오지 않았다(다음 입장자가 기준이 된다).</summary>
        public string RoomVersion => _roomVersion;
        public int ConnectedCount => _peerToPlayer.Count;
        public int PlayerCount => _players.Count;

        /// <summary>게임이 시작된 뒤 접속이 0 이 됐다 — 서버 프로세스를 끝낼 때(1 프로세스 = 1 판).</summary>
        public event Action RoomEmptyAfterGame;

        /// <summary>
        /// [L2] 로비에 누군가 있었다가 전원 나갔다(게임 시작 전). 서버 프로그램이 유예 시간 뒤 종료를 판단한다(<c>-emptyexit</c>).
        /// 다시 누가 들어오면 <see cref="LobbyOccupied"/>.
        /// </summary>
        public event Action LobbyEmptied;

        /// <summary>[L2] 빈 로비에 첫 사람이 들어왔다 — 빈 로비 종료 대기를 푼다.</summary>
        public event Action LobbyOccupied;

        public ServerRoom(ITransport transport, ServerRoomConfig config)
        {
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
            _peerControl = transport as IPeerControl;
            _config = config ?? new ServerRoomConfig();
            _roomVersion = _config.GameVersion ?? "";
            _mapSlotCount = ClampSlots(_config.MapSlotCount);
            _colorCount = ClampColors(_config.ColorCount);
            _transport.PeerConnected += OnPeerConnected;
            _transport.PeerDisconnected += OnPeerDisconnected;
            _transport.DataReceived += OnDataReceived;
        }

        /// <summary>한 줄 상태 — 서버 콘솔 주기 출력용.</summary>
        public string Describe()
        {
            int observers = 0, ai = 0;
            foreach (var p in _players.Values)
            {
                if (p.IsNonPlayer) ai++;
                else if (p.IsObserver) observers++;
            }
            string ver = string.IsNullOrEmpty(_roomVersion) ? "미정" : BuildVersion.Describe(_roomVersion);
            return $"state={State} players={_players.Count - observers - ai} ai={ai} observers={observers} peers={_peerToPlayer.Count} " +
                   $"master={_roomMasterId} stage='{_stageId}' slots={_mapSlotCount} speed={_gameSpeed} version={ver}";
        }

        // ──────────────────────────────────────────────────────────────
        // 전송 이벤트
        // ──────────────────────────────────────────────────────────────

        /// <summary>
        /// [H3-DSb] 시간이 걸리는 접속 정리 — 서버 루프가 전송 <c>Poll()</c> 뒤에 매번 부른다.
        /// 입장 전 시간 초과 · 거절 후 유예가 끝난 접속을 끊는다. 할당 없음(캐시 리스트 재사용).
        /// </summary>
        public void Update()
        {
            double now = NowSec;
            // [H3-DSe] 모아 둔 틱 입력 · 해시를 받는 사람별 묶음으로 내보낸다
            if (_relayCount > 0 && now - _lastRelayFlushSec >= RelayFlushSec) FlushRelay();
            // [H3-DSe] 느리게 받는 접속 — 대기열 상한을 넘으면 끊는다
            if (_peerControl != null && now - _lastBacklogCheckSec >= BacklogCheckSec)
            {
                _lastBacklogCheckSec = now;
                CheckReliableBacklog();
            }

            if (_peerControl == null || (_pendingSince.Count == 0 && _kickAt.Count == 0)) return;

            _dueCache.Clear();
            foreach (var kv in _pendingSince)
                if (now - kv.Value >= JoinTimeoutSec) _dueCache.Add(kv.Key);
            for (int i = 0; i < _dueCache.Count; i++)
                Kick(_dueCache[i], $"{JoinTimeoutSec:0}초 안에 입장하지 않음");

            _dueCache.Clear();
            foreach (var kv in _kickAt)
                if (now >= kv.Value) _dueCache.Add(kv.Key);
            for (int i = 0; i < _dueCache.Count; i++)
                Kick(_dueCache[i], "입장 거절 후 접속 유지");
        }

        /// <summary>대기 중인 틱 입력·해시 묶음을 즉시 전송합니다 (로컬·테스트·배속 펌프용).</summary>
        public void FlushRelayNow()
        {
            if (_relayCount > 0) FlushRelay();
        }

        private double NowSec => _clock.Elapsed.TotalSeconds;

        private void CheckReliableBacklog()
        {
            _dueCache.Clear();
            foreach (var kv in _peerToPlayer)
                if (_peerControl.GetReliableBacklog(kv.Key) > MaxReliableBacklog) _dueCache.Add(kv.Key);
            for (int i = 0; i < _dueCache.Count; i++)
            {
                int peerId = _dueCache[i];
                int pid = _peerToPlayer.TryGetValue(peerId, out int p) ? p : -1;
                Warn($"접속 끊음 player={pid} peer={peerId} addr={AddressOf(peerId)} — 받지 못한 패킷 {_peerControl.GetReliableBacklog(peerId)}개(상한 {MaxReliableBacklog}) · 회선이 너무 느림");
                _peerControl.DisconnectPeer(peerId);   // 이탈 처리는 끊김 이벤트(OnPeerDisconnected)가 평소처럼 한다
            }
        }

        // ──────────────────────────────────────────────────────────────
        // 묶음 전송 (H3-DSe 11-25) — 틱 입력 · 상태 해시는 바로 중계하지 않고 모았다가 받는 사람별 한 메시지로
        //   🔴 순서: 단일 신뢰 순서 채널이라 '보낸 순서 = 받는 순서'가 이탈 처리의 안전 조건이다(X 의 입력이 X 이탈 알림보다 먼저).
        //      그래서 다른 메시지는 반드시 아래 Send* 도우미로 보낸다 — 먼저 묶음을 비운 뒤 보낸다.
        // ──────────────────────────────────────────────────────────────

        /// <summary>보낸 사람을 뺀 전원에게 갈 중계 메시지를 묶음 대기에 넣는다.</summary>
        private void QueueRelay<T>(int senderPeerId, MessageType type, T msg)
        {
            _relayItem.Reset();
            MessageSerializer.WriteMessage(_relayItem, type, msg);
            if (_relayItem.Length > ushort.MaxValue)
            {
                // 묶음 칸(ushort 길이)에 안 들어가는 큰 메시지 — 순서를 지키며 따로 보낸다(정상 판에선 없다)
                FlushRelay();
                _transport.SendToAllExcept(_relayItem, senderPeerId, Reliable);
                return;
            }
            _relayBuf.Put(senderPeerId);
            _relayBuf.Put((ushort)_relayItem.Length);
            _relayBuf.Put(_relayItem.Data, 0, _relayItem.Length);
            _relayCount++;
        }

        /// <summary>대기 중인 중계 메시지를 받는 사람별로 묶어 보낸다(자기가 보낸 것은 빼고). 순서는 받은 순서 그대로.</summary>
        public void FlushRelay()
        {
            _lastRelayFlushSec = NowSec;
            if (_relayCount == 0) return;

            byte[] data = _relayBuf.Data;
            int end = _relayBuf.Length;
            foreach (var kv in _peerToPlayer)
            {
                int receiver = kv.Key;
                BeginBundle();
                int pos = 0;
                while (pos < end)
                {
                    int sender = BitConverter.ToInt32(data, pos);
                    int len = BitConverter.ToUInt16(data, pos + 4);
                    int at = pos + 6;
                    pos = at + len;
                    if (sender == receiver) continue;
                    if (_bundleCount > 0 && _bundle.Length + 2 + len > MaxBundleBytes) SendBundle(receiver);
                    _bundle.Put((ushort)len);
                    _bundle.Put(data, at, len);
                    _bundleCount++;
                }
                if (_bundleCount > 0) SendBundle(receiver);
            }
            _relayBuf.Reset();
            _relayCount = 0;
        }

        private void BeginBundle()
        {
            _bundle.Reset();
            _bundle.Put((byte)MessageType.RelayBundle);
            _bundle.Put((ushort)0);   // 개수 — 보낼 때 채운다
            _bundleCount = 0;
        }

        private void SendBundle(int receiver)
        {
            _bundle.Data[1] = (byte)_bundleCount;
            _bundle.Data[2] = (byte)(_bundleCount >> 8);
            _transport.SendTo(receiver, _bundle, Reliable);
            BeginBundle();
        }

        // 묶음 밖 메시지는 전부 이 셋으로 — 대기 중인 묶음을 먼저 내보내 순서를 지킨다
        private void SendAll(NetDataWriter writer) { FlushRelay(); _transport.SendToAll(writer, Reliable); }
        private void SendAllExcept(NetDataWriter writer, int exceptPeerId) { FlushRelay(); _transport.SendToAllExcept(writer, exceptPeerId, Reliable); }
        private void SendOne(int peerId, NetDataWriter writer) { FlushRelay(); _transport.SendTo(peerId, writer, Reliable); }

        /// <summary>접속을 끊는다(아직 입장 전인 접속만 해당 — 입장한 사람은 끊지 않는다).</summary>
        private void Kick(int peerId, string why)
        {
            _pendingSince.Remove(peerId);
            _kickAt.Remove(peerId);
            if (_peerControl == null) return;
            Warn($"접속 끊음 peer={peerId} addr={AddressOf(peerId)} — {why}");
            _peerControl.DisconnectPeer(peerId);
        }

        /// <summary>입장 거절 → 응답이 도착할 시간을 두고 끊는다(정상 클라는 그 전에 스스로 나간다).</summary>
        private void ScheduleKickAfterReject(int peerId)
        {
            if (_peerToPlayer.ContainsKey(peerId)) return;   // 이미 입장한 사람의 중복 요청 등은 대상 아님
            _pendingSince.Remove(peerId);
            _kickAt[peerId] = NowSec + RejectKickDelaySec;
        }

        private string AddressOf(int peerId) => _peerAddress.TryGetValue(peerId, out var a) ? a : "";

        private void OnPeerConnected(int peerId)
        {
            string address = _peerControl?.GetPeerAddress(peerId) ?? "";
            _peerAddress[peerId] = address;
            _pendingSince[peerId] = NowSec;
            Log($"접속 peer={peerId} — 참가 요청 대기");

            // 같은 주소에서 입장 전 접속이 너무 많다 = 자리 점유 시도. 바로 끊는다.
            if (!string.IsNullOrEmpty(address))
            {
                int sameAddress = 0;
                foreach (var kv in _pendingSince)
                    if (_peerAddress.TryGetValue(kv.Key, out var a) && a == address) sameAddress++;
                if (sameAddress > MaxPendingPerAddress)
                    Kick(peerId, $"같은 주소의 입장 전 접속 {sameAddress}개 (상한 {MaxPendingPerAddress})");
            }
        }

        private void OnPeerDisconnected(int peerId, string reason)
        {
            _pendingSince.Remove(peerId);
            _kickAt.Remove(peerId);
            _peerAddress.Remove(peerId);
            _peerErrorLogs.Remove(peerId);

            if (!_peerToPlayer.TryGetValue(peerId, out int playerId))
            {
                Log($"접속 해제 peer={peerId} (입장 전) — {reason}");
                return;
            }

            bool wasObserver = _players.TryGetValue(playerId, out var info) && info.IsObserver;
            _steamIdOfPlayer.TryGetValue(playerId, out string leavingSteamId);
            if (State == RoomState.InGame && !wasObserver && _config.AllowInGameLateJoin)
            {
                string key = !string.IsNullOrEmpty(leavingSteamId) ? ("steam:" + leavingSteamId) : ("name:" + (info.PlayerName ?? ""));
                _disconnectedInGame[key] = info;
            }
            _players.Remove(playerId);
            _peerToPlayer.Remove(peerId);
            _lastChatSec.Remove(playerId);
            _steamIdOfPlayer.Remove(playerId);   // 같은 계정이 다시 들어올 수 있게(새 토큰 필요)
            Log($"이탈 player={playerId} '{info.PlayerName}' — {reason}");

            var writer = _transport.GetWriter();
            MessageSerializer.WriteMessage(writer, MessageType.PlayerLeft,
                new PlayerLeftMessage { PlayerId = playerId, WasObserver = wasObserver });
            SendAll(writer);

            if (playerId == _roomMasterId) HandOverRoomMaster();

            // 로비가 비면 버전 기준 · 로비 설정을 처음으로 되돌린다 — 다음 첫 입장자가 새 방장 · 새 기준이 된다.
            if (_peerToPlayer.Count == 0 && State == RoomState.Lobby)
            {
                ResetLobby();
                LobbyEmptied?.Invoke();
            }

            BroadcastPlayerList();

            if (_peerToPlayer.Count == 0 && State == RoomState.InGame)
            {
                Log("판 진행 중 전원 이탈 — 방 종료 신호");
                RoomEmptyAfterGame?.Invoke();
            }
        }

        private void OnDataReceived(int peerId, NetDataReader reader)
        {
            MessageType type;
            try { type = MessageSerializer.ReadMessageType(reader); }
            catch (Exception e) { ReportPeerError(peerId, $"메시지 머리 읽기 실패 peer={peerId}: {e.Message}"); return; }

            try
            {
                switch (type)
                {
                    case MessageType.JoinRequest:          HandleJoinRequest(peerId, reader); break;
                    case MessageType.PlayerReady:          HandlePlayerReady(peerId, reader); break;
                    case MessageType.PlayerUpdate:         HandlePlayerUpdate(peerId, reader); break;
                    case MessageType.RoomSettingsRequest:  HandleRoomSettingsRequest(peerId, reader); break;
                    case MessageType.AISlotRequest:        HandleAISlotRequest(peerId, reader); break;
                    case MessageType.LobbySlotEditRequest: HandleLobbySlotEditRequest(peerId, reader); break;
                    case MessageType.Chat:                 HandleChat(peerId, reader); break;
                    case MessageType.StartGameRequest:     HandleStartGameRequest(peerId, reader); break;
                    case MessageType.TickInput:            HandleTickInput(peerId, reader); break;
                    case MessageType.StateHash:            HandleStateHash(peerId, reader); break;
                    case MessageType.DesyncStateReport:    HandleDesyncStateReport(peerId, reader); break;
                    case MessageType.SnapshotRequest:      HandleSnapshotRequest(peerId, reader); break;
                    case MessageType.SnapshotChunk:        HandleSnapshotChunk(peerId, reader); break;
                    case MessageType.SnapshotAck:          HandleSnapshotAck(peerId, reader); break;
                    case MessageType.SceneReady:
                        // 받기만 한다 — 각 클라는 자기 씬이 준비되면 스스로 락스텝을 시작한다(P2P 호스트도 집계 결과를 보내지 않는다).
                        break;
                    default:
                        // 아직 서버가 처리하지 않는 메시지(채팅 등) — 버린다. 종류마다 한 번만 남긴다.
                        //   🔑 기존 디스패처(MessageHandlerCore)처럼 쌓아 두지 않는다 — 서버에선 처리기가 끝내 안 생겨 메모리만 는다.
                        if (_unhandledLogged.Add(type)) Warn($"아직 처리하지 않는 메시지 {type} — 버림 (이후 같은 종류는 조용히)");
                        break;
                }
            }
            catch (Exception e)
            {
                ReportPeerError(peerId, $"메시지 처리 예외 {type} peer={peerId}: {e}");
            }
        }

        /// <summary>
        /// [H3-DSb] 접속 하나에서 나온 오류를 남긴다 — 쓰레기 패킷으로 로그를 불리지 못하게 접속당 <see cref="MaxErrorLogsPerPeer"/>개까지만.
        /// 상한에 닿으면: 입장 전 접속은 끊는다(정상 클라가 아니다). 입장한 사람은 판을 깨지 않도록 끊지 않고 로그만 생략한다.
        /// </summary>
        private void ReportPeerError(int peerId, string message)
        {
            _peerErrorLogs.TryGetValue(peerId, out int n);
            _peerErrorLogs[peerId] = ++n;
            if (n > MaxErrorLogsPerPeer) return;

            Error(message);
            if (n < MaxErrorLogsPerPeer) return;

            if (_peerToPlayer.ContainsKey(peerId))
                Warn($"peer={peerId} 오류 {MaxErrorLogsPerPeer}회 — 이후 이 접속의 오류 로그는 생략");
            else
                Kick(peerId, $"입장 전 오류 {MaxErrorLogsPerPeer}회");
        }

        // ──────────────────────────────────────────────────────────────
        // 입장 — 규칙은 P2P 호스트(NetworkSession.HandleJoinRequest)와 같은 순서
        // ──────────────────────────────────────────────────────────────

        private void HandleJoinRequest(int peerId, NetDataReader reader)
        {
            var request = MessageSerializer.ReadData<JoinRequestMessage>(reader);

            if (_peerToPlayer.ContainsKey(peerId))
            {
                Warn($"중복 참가 요청 무시 peer={peerId}");
                return;
            }

            if (State != RoomState.Lobby)
            {
                if (_config.AllowInGameLateJoin && _hasLastGameStart)
                {
                    HandleInGameLateJoin(peerId, request);
                    return;
                }
                Reject(peerId, request.PlayerName, "게임 진행 중");
                return;
            }

            // ① 서버와 같은 메시지 형식인가 — 다르면 아래 필드들을 믿을 수 없으니 가장 먼저 본다.
            if (request.ProtocolVersion != NetworkConst.ProtocolVersion)
            {
                Reject(peerId, request.PlayerName,
                    $"프로토콜 불일치 — 서버 {NetworkConst.ProtocolVersion} / 참가자 {request.ProtocolVersion}",
                    JoinRejectCode.ProtocolMismatch);
                return;
            }

            // ①-b 입장 토큰 (H3-DSb · D11) — 방 배정 관리자가 띄운 서버만. 토큰 값은 로그에 남기지 않는다.
            string steamId = null;
            if (_config.JoinSecret != null)
            {
                var tr = JoinToken.Verify(_config.JoinSecret, _config.RoomId, request.JoinToken,
                                              DateTimeOffset.UtcNow.ToUnixTimeSeconds(), out steamId);
                if (tr != JoinToken.Result.Ok)
                {
                    Reject(peerId, request.PlayerName, $"입장 토큰 {tr}", JoinRejectCode.AuthFailed);
                    return;
                }
                if (_steamIdOfPlayer.ContainsValue(steamId))
                {
                    Reject(peerId, request.PlayerName, $"같은 Steam 계정이 이미 입장해 있음 steam={steamId}", JoinRejectCode.AuthFailed);
                    return;
                }
            }

            // ② 클라끼리 같은 게임인가 — 방 기준(설정값 또는 방장 값)과 비교. 기준이 아직 없으면 이 사람이 기준이 된다(아래 입장 확정 때).
            if (string.IsNullOrEmpty(_roomVersion)
                    ? string.IsNullOrEmpty(request.Version)
                    : !BuildVersion.IsCompatible(request.Version, _roomVersion))
            {
                Reject(peerId, request.PlayerName,
                    $"버전 불일치 — 방 {(string.IsNullOrEmpty(_roomVersion) ? "미정" : BuildVersion.Describe(_roomVersion))} / 참가자 {BuildVersion.Describe(request.Version)}");
                return;
            }

            // 비밀번호 값은 로그에 남기지 않는다.
            if (!string.IsNullOrEmpty(_config.Password))
            {
                // [H3-DSb] 같은 주소의 대입 시도 — 잠겨 있으면 맞든 틀리든 비교하지 않는다.
                string address = AddressOf(peerId);
                if (IsPasswordLocked(address))
                {
                    Reject(peerId, request.PlayerName, "비밀번호 시도 횟수 초과 — 잠시 후 다시 시도");
                    return;
                }

                if (!string.Equals(request.Password ?? string.Empty, _config.Password, StringComparison.Ordinal))
                {
                    var code = string.IsNullOrEmpty(request.Password) ? JoinRejectCode.PasswordRequired : JoinRejectCode.WrongPassword;
                    if (code == JoinRejectCode.WrongPassword) CountPasswordFailure(address);   // 비번 없이 처음 두드린 건 세지 않는다(비번 창을 띄우는 정상 흐름)
                    Reject(peerId, request.PlayerName, code.ToString(), code);
                    return;
                }
            }

            if (!WordFilter.IsNicknameAllowed(request.PlayerName, out string bannedWord))
            {
                Warn($"참가 거절: 금칙어 유저명 '{request.PlayerName}' (걸린 단어: {bannedWord})");
                SendJoinResponse(peerId, false, -1, "사용할 수 없는 이름입니다");
                ScheduleKickAfterReject(peerId);
                return;
            }

            if (_peerToPlayer.Count >= NetworkConst.MaxConnectedHumans)
            {
                Reject(peerId, request.PlayerName, "최대 인원 초과");
                return;
            }

            bool asObserver = HumanSlotsFull();
            int playerId = _nextPlayerId++;
            // 방장 자리 — 토큰 방이면 확인된 Steam ID 로(닉네임으로 가로챌 수 없다), 아니면 기존대로 이름으로.
            bool reservedForThis;
            if (steamId != null)
                reservedForThis = string.IsNullOrEmpty(_config.ReservedMasterSteamId) || steamId == _config.ReservedMasterSteamId;
            else
                reservedForThis = string.IsNullOrEmpty(_config.ReservedMasterName)
                    || string.Equals(request.PlayerName, _config.ReservedMasterName, StringComparison.Ordinal);
            bool isMaster = _roomMasterId < 0 && reservedForThis;
            var info = new PlayerInfo
            {
                PlayerId = playerId,
                PlayerName = request.PlayerName,
                IsReady = asObserver,             // 관전자는 시작을 막지 않게 true (호스트와 같음)
                IsHost = isMaster,                // 방장 표시 — 클라는 '호스트 자리'로 읽는다 (클래스 주석)
                IsObserver = asObserver,
                TeamId = playerId % MaxTeams,
                Faction = DefaultFaction,
                ColorIndex = -1,                  // 아래 BroadcastPlayerList 의 색 정리가 채운다
                // 제보 코드 — 형식 검사를 통과한 것만 싣는다(호스트 HandleJoinRequest 와 같음). 검사 없이 남의 매치 로그에 퍼뜨리지 않는다.
            };

            _players[playerId] = info;
            _peerToPlayer[peerId] = playerId;
            _pendingSince.Remove(peerId);   // 입장 완료 — 입장 시간 초과 대상에서 뺀다
            if (isMaster) _roomMasterId = playerId;
            if (steamId != null) _steamIdOfPlayer[playerId] = steamId;
            if (_peerToPlayer.Count == 1) LobbyOccupied?.Invoke();

            if (string.IsNullOrEmpty(_roomVersion))
            {
                _roomVersion = request.Version;
                Log($"방 버전 기준 = 첫 입장자 {BuildVersion.Describe(_roomVersion)}");
            }

            SendJoinResponse(peerId, true, playerId, "");
            BroadcastPlayerList();
            Log($"참가 player={playerId} '{request.PlayerName}'{(isMaster ? " (방장)" : "")}{(asObserver ? " (관전 — 정원 가득)" : "")} peer={peerId}{(steamId != null ? " steam=" + steamId : "")}");
        }

        private void Reject(int peerId, string name, string reason, JoinRejectCode code = JoinRejectCode.None)
        {
            Warn($"참가 거절 '{name}' peer={peerId}: {reason}");
            SendJoinResponse(peerId, false, -1, reason, code);
            ScheduleKickAfterReject(peerId);
        }

        // [H3-DSb] 비밀번호 대입 제한 — 주소별. 주소를 모르면(전송이 알려 주지 않으면) 제한하지 않는다.
        private bool IsPasswordLocked(string address)
        {
            if (string.IsNullOrEmpty(address) || !_passwordFailures.TryGetValue(address, out var f)) return false;
            if (NowSec < f.LockedUntilSec) return true;
            if (f.LockedUntilSec > 0) _passwordFailures.Remove(address);   // 잠금이 풀렸다 — 처음부터 다시 센다
            return false;
        }

        private void CountPasswordFailure(string address)
        {
            if (string.IsNullOrEmpty(address)) return;
            double now = NowSec;
            _passwordFailures.TryGetValue(address, out var f);
            if (f.Count == 0 || now - f.WindowStartSec > PasswordLockoutSec)
            {
                f.Count = 0;
                f.WindowStartSec = now;
            }
            f.Count++;
            if (f.Count >= MaxPasswordFailuresPerAddress)
            {
                f.LockedUntilSec = now + PasswordLockoutSec;
                Warn($"비밀번호 {f.Count}회 틀림 addr={address} — {PasswordLockoutSec:0}초 잠금");
            }
            _passwordFailures[address] = f;
        }

        private void SendJoinResponse(int peerId, bool accepted, int playerId, string reason,
                                      JoinRejectCode code = JoinRejectCode.None)
        {
            var writer = _transport.GetWriter();
            MessageSerializer.WriteMessage(writer, MessageType.JoinResponse, new JoinResponseMessage
            {
                Accepted = accepted,
                PlayerId = playerId,
                RejectReason = reason,
                RejectCode = (int)code,
                IsDedicatedServer = true,
            });
            SendOne(peerId, writer);
        }

        // ──────────────────────────────────────────────────────────────
        // 방장
        // ──────────────────────────────────────────────────────────────

        /// <summary>방장이 나갔다 — 남은 사람 중 PlayerId 가 가장 작은(먼저 들어온) 사람에게 넘긴다(D3). 게임 중에도 표시만 옮긴다.</summary>
        private void HandOverRoomMaster()
        {
            _roomMasterId = -1;
            foreach (var p in _players.Values)
            {
                if (p.IsNonPlayer) continue;
                var next = p;
                next.IsHost = true;
                _players[p.PlayerId] = next;
                _roomMasterId = p.PlayerId;
                Log($"방장 위임 → player={p.PlayerId} '{p.PlayerName}'");
                break;
            }
        }

        /// <summary>요청을 보낸 사람이 방장이고 로비 중인가. 아니면 버린다(조작된 클라 · 늦게 온 요청).</summary>
        private bool IsMasterRequest(int peerId, string what)
        {
            if (!_peerToPlayer.TryGetValue(peerId, out int sender) || sender != _roomMasterId)
            {
                Warn($"{what} 거절 — 방장이 아님 peer={peerId}");
                return false;
            }
            if (State != RoomState.Lobby)
            {
                Warn($"{what} 거절 — 로비가 아님");
                return false;
            }
            return true;
        }

        private void HandleRoomSettingsRequest(int peerId, NetDataReader reader)
        {
            var msg = MessageSerializer.ReadData<RoomSettingsRequestMessage>(reader);
            if (!IsMasterRequest(peerId, "방 설정")) return;

            string newStage = msg.StageId ?? "";
            if (newStage != _stageId) ClearSpawnPicks();   // [JD-A1-2b] 위치 번호는 맵마다 뜻이 다르다 → 맵을 바꾸면 모두 무작위로
            _stageId = newStage;
            _gameSpeed = msg.GameSpeed < 1 ? 1 : msg.GameSpeed;
            _mapSlotCount = ClampSlots(msg.MapSlotCount);
            if (msg.ColorCount > 0) _colorCount = ClampColors(msg.ColorCount);   // 0 = 모름 → 그대로
            // 슬롯 그룹 — 길이가 맞고 값이 범위 안일 때만 받는다(아니면 그룹 없음 = 기존 규칙)
            bool seatsOk = msg.SeatControls != null && msg.SeatControls.Length > 0 && msg.SeatControls.Length <= _mapSlotCount &&
                           msg.SeatTeams != null && msg.SeatTeams.Length == msg.SeatControls.Length;
            for (int i = 0; seatsOk && i < msg.SeatControls.Length; i++)
                seatsOk = msg.SeatControls[i] >= 0 && msg.SeatControls[i] <= 2 && msg.SeatTeams[i] >= -1 && msg.SeatTeams[i] < MaxTeams;
            if (msg.SeatControls != null && msg.SeatControls.Length > 0 && !seatsOk)
                Warn($"방 설정 — 그룹 자리 값이 맞지 않아 그룹 없이 진행 (자리 {msg.SeatControls.Length} · 정원 {_mapSlotCount})");
            _seatControls = seatsOk ? (int[])msg.SeatControls.Clone() : null;
            _seatTeams = seatsOk ? (int[])msg.SeatTeams.Clone() : null;
            EnforceMapSlotCapacity();
            BroadcastPlayerList();
            Log($"방 설정 stage='{_stageId}' slots={_mapSlotCount} speed={_gameSpeed} colors={_colorCount}" +
                (_seatControls != null ? $" seats={_seatControls.Length}" : ""));
        }

        private void HandleAISlotRequest(int peerId, NetDataReader reader)
        {
            var msg = MessageSerializer.ReadData<AISlotRequestMessage>(reader);
            if (!IsMasterRequest(peerId, "AI 슬롯 추가")) return;
            if (msg.Faction != DefaultFaction) { Warn($"AI 슬롯 거절 — 비활성 진영 {msg.Faction}"); return; }
            if (msg.TeamId < 0 || msg.TeamId >= MaxTeams) { Warn($"AI 슬롯 거절 — 팀 범위 밖 {msg.TeamId}"); return; }
            if (ActivePlayerCount() >= _mapSlotCount) { Warn($"AI 슬롯 거절 — 맵 정원 {_mapSlotCount} 가득"); BroadcastPlayerList(); return; }
            int seatSlot = 0;
            int teamId = msg.TeamId;
            if (_seatControls != null)
            {
                // 그룹 맵 — 지정한 자리가 비어 있고 AI 를 받을 때만(0 = 서버가 고름). 찬 자리 요청은 거절 → 중복 요청이 자리 수에서 멈춘다
                int seat = msg.SeatSlot > 0 ? msg.SeatSlot - 1 : FreeSeat(isAI: true, preferTeam: msg.TeamId, exceptId: -1);
                if (!IsSeatOpenFor(seat, isAI: true, exceptId: -1)) { Warn($"AI 슬롯 거절 — 자리 {seat} 가 찼거나 AI 를 받지 않음"); BroadcastPlayerList(); return; }
                seatSlot = seat + 1;
                if (_seatTeams[seat] >= 0) teamId = _seatTeams[seat];
            }

            string name = string.IsNullOrEmpty(msg.PlayerName) ? "[AI]" : msg.PlayerName;
            if (name.Length > MaxAiNameLength) name = name.Substring(0, MaxAiNameLength);

            int aiId = _nextPlayerId++;
            _players[aiId] = new PlayerInfo
            {
                PlayerId = aiId,
                PlayerName = name,
                IsReady = true,
                IsHost = false,
                TeamId = teamId,
                Faction = msg.Faction,
                IsObserver = false,
                IsNonPlayer = true,
                AiDifficulty = msg.Difficulty,
                ColorIndex = -1,
                SeatSlot = seatSlot,
            };
            BroadcastPlayerList();
            Log($"AI 슬롯 추가 player={aiId} team={msg.TeamId} diff={msg.Difficulty}");
        }

        /// <summary>
        /// [L2] 자리 편집 — 호스트 쪽 <c>RemoveAISlot</c> · <c>SetAITeam</c> · <c>SetAISlotDifficulty</c> · <c>SetAIColor</c> · <c>SetObserver</c> 와 같은 규칙.
        /// 거절하면 아무것도 바꾸지 않고 명부만 다시 보낸다 — 방장 화면의 드롭다운을 서버 값으로 되돌리기 위해서다.
        /// </summary>
        private void HandleLobbySlotEditRequest(int peerId, NetDataReader reader)
        {
            var msg = MessageSerializer.ReadData<LobbySlotEditRequestMessage>(reader);
            if (!IsMasterRequest(peerId, "자리 편집")) return;

            var op = (LobbySlotEditOp)msg.Op;
            if (!_players.TryGetValue(msg.TargetPlayerId, out var p))
            {
                Warn($"자리 편집 {op} 거절 — 없는 player={msg.TargetPlayerId}");
                BroadcastPlayerList();
                return;
            }

            string why = null;
            switch (op)
            {
                case LobbySlotEditOp.RemoveAI:
                    if (!p.IsNonPlayer) { why = "AI 가 아님"; break; }
                    if (SeatControlOf(p) == 2) { why = "그룹 맵 — AI 고정 자리는 삭제 잠금"; break; }
                    _players.Remove(p.PlayerId);
                    break;

                case LobbySlotEditOp.SetAITeam:
                    if (!p.IsNonPlayer) { why = "AI 가 아님"; break; }
                    if (msg.Value < 0 || msg.Value >= MaxTeams) { why = $"팀 범위 밖 {msg.Value}"; break; }
                    if (SeatTeamOf(p) >= 0) { why = "그룹 맵 — 자리 팀이 정해져 있음"; break; }
                    p.TeamId = msg.Value;
                    _players[p.PlayerId] = p;
                    break;

                case LobbySlotEditOp.SetAIDifficulty:
                    if (!p.IsNonPlayer) { why = "AI 가 아님"; break; }
                    p.AiDifficulty = msg.Value;
                    if (!string.IsNullOrEmpty(msg.Name))
                        p.PlayerName = msg.Name.Length > MaxAiNameLength ? msg.Name.Substring(0, MaxAiNameLength) : msg.Name;
                    _players[p.PlayerId] = p;
                    break;

                case LobbySlotEditOp.SetAIColor:
                    if (!p.IsNonPlayer) { why = "AI 가 아님"; break; }
                    if (!IsColorAvailable(msg.Value, p.PlayerId)) { why = $"쓸 수 없는 색 {msg.Value}"; break; }
                    p.ColorIndex = msg.Value;
                    _players[p.PlayerId] = p;
                    break;

                case LobbySlotEditOp.SetObserver:
                {
                    if (p.IsNonPlayer) { why = "AI 는 관전으로 돌릴 수 없음 — 삭제한다"; break; }
                    bool toObserver = msg.Value != 0;
                    if (p.IsObserver == toObserver) break;
                    // 관전 → 플레이는 맵 정원 안에서만 (호스트 RequestObserverSelf · 서버 PlayerUpdate 와 같은 기준)
                    if (!toObserver && HumanSlotsFull()) { why = $"맵 정원 {_mapSlotCount} 가득 (그룹 맵이면 사람이 앉을 빈 자리 없음)"; break; }
                    p.IsObserver = toObserver;
                    // 관전자는 시작을 막지 않게 준비 상태. 플레이로 넣은 다른 사람은 본인이 준비를 누르게 한다(방장 자신은 준비 검사 밖).
                    p.IsReady = toObserver || p.PlayerId == _roomMasterId;
                    _players[p.PlayerId] = p;
                    break;
                }

                case LobbySlotEditOp.SetAISpawnPick:
                    if (!p.IsNonPlayer) { why = "AI 가 아님"; break; }
                    if (!IsSpawnPickOpen(msg.Value, p.PlayerId, p.IsObserver)) { why = $"고를 수 없는 시작 위치 {msg.Value}"; break; }
                    p.SpawnPick = msg.Value;
                    _players[p.PlayerId] = p;
                    break;

                default:
                    why = $"알 수 없는 작업 {msg.Op}";
                    break;
            }

            if (why != null) Warn($"자리 편집 {op} 거절 player={msg.TargetPlayerId}: {why}");
            else Log($"자리 편집 {op} player={msg.TargetPlayerId} value={msg.Value}");
            BroadcastPlayerList();
        }

        private void HandleStartGameRequest(int peerId, NetDataReader reader)
        {
            var msg = MessageSerializer.ReadData<StartGameRequestMessage>(reader);
            if (!IsMasterRequest(peerId, "게임 시작")) return;

            // 준비 — 호스트 AreAllPlayersReady 와 같은 기준(AI · 관전자 · 방장 제외)
            foreach (var p in _players.Values)
            {
                if (p.IsNonPlayer || p.IsObserver || p.PlayerId == _roomMasterId) continue;
                if (!p.IsReady) { Warn($"게임 시작 거절 — 준비 안 됨 player={p.PlayerId}"); return; }
            }

            var start = msg.Start;
            if (!ValidateRoster(start, out string why))
            {
                Warn($"게임 시작 거절 — 명부 불일치: {why}");
                return;
            }

            // 시드 — 서버가 정한다. 개발 옵션(-devseed)이면 방장 값을 그대로 쓴다(야간 재현).
            //   🔑 장비 끄기 팀(Key 21)은 방장이 자기 시드로 골라 목록째 실어 보낸다 → 시드를 바꿔도 전원이 같은 목록을 쓴다(발산 없음).
            //   시작 위치 셔플은 각 클라가 아래 시드로 계산하므로 전원 같다.
            if (!(_config.AllowClientSeed && start.RandomSeed != 0))
                start.RandomSeed = NewSeed();

            State = RoomState.InGame;
            _lastGameStart = start;
            _hasLastGameStart = true;
            _disconnectedInGame.Clear();
            _desyncRecovery.Clear();
            _gameTeams.Clear();
            if (start.RosterTeamIds != null)
                for (int k = 0; k < start.RosterPlayerIds.Length; k++) _gameTeams[start.RosterPlayerIds[k]] = start.RosterTeamIds[k];
            _hashTally.Clear();
            _desyncNoticesSent = 0;

            var writer = _transport.GetWriter();
            MessageSerializer.WriteMessage(writer, MessageType.GameStart, start);
            SendAll(writer);   // 방장 포함 — 방장도 클라와 같은 경로로 적용한다
            Log($"게임 시작 seed={start.RandomSeed}{(_config.AllowClientSeed ? " (개발: 방장 시드 허용)" : "")} stage='{start.MapName}' " +
                $"roster={start.RosterPlayerIds?.Length ?? 0} speed={start.SpeedMultiplier}");
        }

        /// <summary>시작 메시지 명부가 서버 로비와 같은가 — PlayerId(관전 제외, 오름차순) · AI 여부 · 배열 길이.</summary>
        private bool ValidateRoster(GameStartMessage start, out string why)
        {
            var ids = start.RosterPlayerIds;
            int n = ids?.Length ?? 0;
            int expected = 0;
            foreach (var p in _players.Values) if (!p.IsObserver) expected++;
            if (n != expected) { why = $"인원 {n} / 서버 {expected}"; return false; }
            if (n == 0) { why = "참가자 0명"; return false; }
            if (Len(start.RosterFactions) != n || Len(start.RosterIsAI) != n || Len(start.RosterAiDifficulty) != n
                || Len(start.RosterTeamIds) != n || Len(start.RosterColorIndices) != n
                || (start.RosterSlotIndex != null && start.RosterSlotIndex.Length < n)   // 길이 = 시작 위치 수(참가자 이상) — 같음 검사는 자리보다 적은 판을 막았다(11-26)
                || (start.RosterSeatIndex != null && start.RosterSeatIndex.Length != start.RosterPlayerIds.Length))
            { why = "배열 길이 불일치"; return false; }

            int i = 0;
            foreach (var p in _players.Values)     // SortedDictionary = PlayerId 오름차순 (호스트 명부와 같은 순서)
            {
                if (p.IsObserver) continue;
                if (ids[i] != p.PlayerId) { why = $"{i}번 PlayerId {ids[i]} / 서버 {p.PlayerId}"; return false; }
                if ((start.RosterIsAI[i] != 0) != p.IsNonPlayer) { why = $"player={p.PlayerId} AI 여부 다름"; return false; }
                i++;
            }
            why = null;
            return true;
        }

        private static int Len(int[] a) => a?.Length ?? 0;

        private static uint NewSeed()
        {
            uint s = 0;
            var buf = new byte[4];
            using (var rng = System.Security.Cryptography.RandomNumberGenerator.Create())
            {
                while (s == 0)
                {
                    rng.GetBytes(buf);
                    s = BitConverter.ToUInt32(buf, 0);
                }
            }
            return s;
        }

        // ──────────────────────────────────────────────────────────────
        // 로비
        // ──────────────────────────────────────────────────────────────

        private void HandlePlayerReady(int peerId, NetDataReader reader)
        {
            var msg = MessageSerializer.ReadData<PlayerReadyMessage>(reader);
            // 본인 것만 — 호스트 쪽은 이 검사가 없지만 서버는 남의 준비 상태를 바꾸는 요청을 받지 않는다.
            if (!_peerToPlayer.TryGetValue(peerId, out int sender) || sender != msg.PlayerId) return;
            if (!_players.TryGetValue(msg.PlayerId, out var p)) return;

            p.IsReady = msg.IsReady;
            _players[msg.PlayerId] = p;

            var writer = _transport.GetWriter();
            MessageSerializer.WriteMessage(writer, MessageType.PlayerReady, msg);
            SendAllExcept(writer, peerId);
        }

        private void HandlePlayerUpdate(int peerId, NetDataReader reader)
        {
            var updated = MessageSerializer.ReadData<PlayerUpdateMessage>(reader).Player;
            if (State != RoomState.Lobby) return;
            if (!_peerToPlayer.TryGetValue(peerId, out int sender) || sender != updated.PlayerId) return;
            if (!_players.TryGetValue(updated.PlayerId, out var p)) return;
            if (updated.Faction < 0) return;
            if (updated.TeamId < 0 || updated.TeamId >= MaxTeams) return;

            p.TeamId = updated.TeamId;
            p.Faction = updated.Faction;
            // [슬롯 그룹] 자리 바꾸기 요청 — 비어 있고 사람을 받는 자리일 때만 (호스트 HandlePlayerUpdate 와 같은 규칙)
            bool seatMoved = false;
            if (_seatControls != null && updated.SeatSlot > 0 && updated.SeatSlot != p.SeatSlot)
            {
                if (IsSeatOpenFor(updated.SeatSlot - 1, isAI: false, exceptId: updated.PlayerId))
                {
                    p.SeatSlot = updated.SeatSlot;
                    p.IsObserver = false;
                    seatMoved = true;
                }
                else Warn($"자리 {updated.SeatSlot - 1} 요청 거절 player={updated.PlayerId}");
            }
            // 관전 → 플레이 전환은 맵 정원 안에서만 (호스트와 같음). 거절하면 아래 재전파가 요청자 화면을 되돌린다.
            if (!seatMoved && !(p.IsObserver && !updated.IsObserver && HumanSlotsFull()))
                p.IsObserver = updated.IsObserver;
            if (updated.ColorIndex != p.ColorIndex && !p.IsObserver && IsColorAvailable(updated.ColorIndex, updated.PlayerId))
                p.ColorIndex = updated.ColorIndex;
            // [JD-A1-2b] 시작 위치 — 바뀐 경우에만, 비어 있고 범위 안일 때 (호스트 HandlePlayerUpdate 와 같은 규칙)
            if (updated.SpawnPick != p.SpawnPick && IsSpawnPickOpen(updated.SpawnPick, updated.PlayerId, p.IsObserver))
                p.SpawnPick = updated.SpawnPick;
            _players[updated.PlayerId] = p;

            BroadcastPlayerList();
        }

        private void BroadcastPlayerList()
        {
            EnforceSeats();   // [슬롯 그룹] 명단이 바뀌는 경로가 모두 여기를 지난다 — 호스트 BroadcastPlayerList 와 같은 자리
            NormalizeColors();
            NormalizeSpawnPicks();

            var arr = new PlayerInfo[_players.Count];
            int i = 0;
            foreach (var p in _players.Values) arr[i++] = p;

            var writer = _transport.GetWriter();
            MessageSerializer.WriteMessage(writer, MessageType.PlayerList, new PlayerListMessage
            {
                Players = arr,
                GameSpeed = _gameSpeed,
                StageId = _stageId,
            });
            SendAll(writer);
        }

        /// <summary>
        /// 맵 정원을 넘는 참가자 정리 — 호스트 <c>EnforceMapSlotCapacity</c> 와 같은 규칙:
        /// AI 를 먼저(나중에 추가된 것부터) 빼고, 그래도 넘치면 나중에 들어온 사람부터 관전으로.
        /// </summary>
        private void EnforceMapSlotCapacity()
        {
            if (ActivePlayerCount() <= _mapSlotCount) return;

            var aiIds = new List<int>();
            foreach (var p in _players.Values) if (!p.IsObserver && p.IsNonPlayer) aiIds.Add(p.PlayerId);
            for (int k = aiIds.Count - 1; k >= 0 && ActivePlayerCount() > _mapSlotCount; k--)
                _players.Remove(aiIds[k]);

            var humanIds = new List<int>();
            foreach (var p in _players.Values) if (!p.IsObserver && !p.IsNonPlayer) humanIds.Add(p.PlayerId);
            for (int k = humanIds.Count - 1; k >= 0 && ActivePlayerCount() > _mapSlotCount; k--)
            {
                var pl = _players[humanIds[k]];
                pl.IsObserver = true;
                pl.IsReady = true;
                _players[humanIds[k]] = pl;
            }
        }

        /// <summary>
        /// 그룹 자리 정리 — 호스트 <c>EnforceSeats</c> ①② 와 같은 규칙(먼저 들어온 쪽이 자리를 지킨다):
        /// 자리가 안 맞으면 빈 자리를 새로 고르고, 없으면 AI 는 빼고 사람은 관전으로. 자리 팀을 덮어 쓴다.
        /// 'AI 고정' 빈 자리 채우기는 방장이 AI 슬롯 요청으로 한다(서버는 AI 이름표 · 난이도 · 고정 값을 모른다).
        /// </summary>
        private void EnforceSeats()
        {
            if (_seatControls == null)
            {
                var stale = new List<int>();
                foreach (var p in _players.Values) if (p.SeatSlot != 0) stale.Add(p.PlayerId);
                foreach (int id in stale) { var p = _players[id]; p.SeatSlot = 0; _players[id] = p; }
                return;
            }
            int n = _seatControls.Length;
            var taken = new bool[n];
            var ids = new List<int>(_players.Keys);
            ids.Sort();
            var needSeat = new List<int>();
            foreach (int id in ids)
            {
                var p = _players[id];
                if (p.IsObserver) { if (p.SeatSlot != 0) { p.SeatSlot = 0; _players[id] = p; } continue; }
                int s = p.SeatSlot - 1;
                if (s >= 0 && s < n && !taken[s] && SeatAccepts(s, p.IsNonPlayer)) taken[s] = true;
                else needSeat.Add(id);
            }
            foreach (int id in needSeat)
            {
                var p = _players[id];
                int pick = PickSeat(p.IsNonPlayer, p.TeamId, taken);
                if (pick >= 0) { taken[pick] = true; p.SeatSlot = pick + 1; }
                else if (p.IsNonPlayer) { _players.Remove(id); continue; }
                else { p.IsObserver = true; p.IsReady = true; p.SeatSlot = 0; }
                _players[id] = p;
            }
            foreach (int id in ids)
            {
                if (!_players.TryGetValue(id, out var p) || p.IsObserver || p.SeatSlot <= 0) continue;
                int team = _seatTeams[p.SeatSlot - 1];
                if (team >= 0 && p.TeamId != team) { p.TeamId = team; _players[id] = p; }
            }
        }

        /// <summary>사람이 더 플레이로 들어갈 수 없는가 — 그룹 맵이면 사람이 앉을 빈 자리가 없을 때, 아니면 맵 정원.</summary>
        private bool HumanSlotsFull()
            => _seatControls != null ? FreeSeat(isAI: false, preferTeam: -1, exceptId: -1) < 0
                                     : ActivePlayerCount() >= _mapSlotCount;

        private bool SeatAccepts(int seat, bool isAI)
            => seat >= 0 && seat < _seatControls.Length && (_seatControls[seat] == 0 || (_seatControls[seat] == 2) == isAI);

        private bool IsSeatOpenFor(int seat, bool isAI, int exceptId)
        {
            if (_seatControls == null || !SeatAccepts(seat, isAI)) return false;
            foreach (var p in _players.Values)
                if (!p.IsObserver && p.PlayerId != exceptId && p.SeatSlot == seat + 1) return false;
            return true;
        }

        private int FreeSeat(bool isAI, int preferTeam, int exceptId)
        {
            var taken = new bool[_seatControls.Length];
            foreach (var p in _players.Values)
                if (!p.IsObserver && p.PlayerId != exceptId && p.SeatSlot > 0 && p.SeatSlot <= taken.Length) taken[p.SeatSlot - 1] = true;
            return PickSeat(isAI, preferTeam, taken);
        }

        /// <summary>게임 쪽 <c>SlotGroups.PickSeat</c> 와 같은 순서 — 팀이 맞는 고정 자리 → 팀이 맞는 자리 → 고정 자리 → 아무 자리.</summary>
        private int PickSeat(bool isAI, int preferTeam, bool[] taken)
        {
            int n = _seatControls.Length;
            for (int pass = 0; pass < 4; pass++)
            {
                if (pass < 2 && preferTeam < 0) continue;
                bool needTeam = pass < 2;
                bool needExact = pass % 2 == 0;
                for (int s = 0; s < n; s++)
                {
                    if (taken[s] || !SeatAccepts(s, isAI)) continue;
                    if (needExact && _seatControls[s] == 0) continue;
                    if (needTeam && _seatTeams[s] >= 0 && _seatTeams[s] != preferTeam) continue;
                    return s;
                }
            }
            return -1;
        }

        private int SeatControlOf(PlayerInfo p)
            => _seatControls != null && p.SeatSlot > 0 && p.SeatSlot <= _seatControls.Length ? _seatControls[p.SeatSlot - 1] : -1;

        private int SeatTeamOf(PlayerInfo p)
            => _seatTeams != null && p.SeatSlot > 0 && p.SeatSlot <= _seatTeams.Length ? _seatTeams[p.SeatSlot - 1] : -1;

        private void ResetLobby()
        {
            _roomVersion = _config.GameVersion ?? "";
            _roomMasterId = -1;
            _stageId = "";
            _gameSpeed = 1;
            _mapSlotCount = ClampSlots(_config.MapSlotCount);
            _colorCount = ClampColors(_config.ColorCount);
            _seatControls = null;
            _seatTeams = null;
            _players.Clear();   // 남은 AI 슬롯도 지운다 — 다음 방장이 새로 꾸린다
            Log("방이 비어 로비 초기화 (버전 기준 · 방장 · 설정 · AI 슬롯)");
        }

        private static int ClampSlots(int n) => n < 1 ? 1 : (n > NetworkConst.MaxPlayers ? NetworkConst.MaxPlayers : n);
        /// <summary>색 칸 수 — 1~64 (정리 비트마스크가 ulong 이라 64 가 상한).</summary>
        private static int ClampColors(int n) => n < 1 ? 1 : (n > 64 ? 64 : n);

        private int ActivePlayerCount()
        {
            int n = 0;
            foreach (var p in _players.Values) if (!p.IsObserver) n++;
            return n;
        }

        private bool IsColorAvailable(int color, int forPlayerId)
        {
            if (color < 0 || color >= _colorCount) return false;
            foreach (var p in _players.Values)
                if (p.PlayerId != forPlayerId && !p.IsObserver && p.ColorIndex == color) return false;
            return true;
        }

        // ── [JD-A1-2b] 로비 시작 위치 선택 — 호스트 NetworkSession.SpawnPicks 와 같은 규칙 ──
        //   SpawnPick = 위치 번호 + 1, 0 = 무작위. 그룹 맵(_seatControls) · 관전자는 늘 0. 범위 = 맵 정원(_mapSlotCount = 시작 위치 수).

        /// <summary>이 시작 위치를 이 참가자가 고를 수 있는가 — 0(무작위)은 늘 된다.</summary>
        private bool IsSpawnPickOpen(int pick, int forPlayerId, bool isObserver)
        {
            if (pick == 0) return true;
            if (isObserver || _seatControls != null || pick < 1 || pick > _mapSlotCount) return false;
            foreach (var p in _players.Values)
                if (p.PlayerId != forPlayerId && !p.IsObserver && p.SpawnPick == pick) return false;
            return true;
        }

        /// <summary>시작 위치 정리 — 관전자 · 그룹 맵 · 범위 밖은 무작위로, 겹치면 먼저 들어온 쪽(작은 PlayerId)이 지킨다.</summary>
        private void NormalizeSpawnPicks()
        {
            ulong used = 0;
            var ids = new List<int>(_players.Keys);   // 로비에서만 — 핫패스 아님 (SortedDictionary 라 오름차순)
            foreach (int id in ids)
            {
                var p = _players[id];
                int want = p.IsObserver || _seatControls != null ? 0 : p.SpawnPick;
                if (want > 0 && (want > _mapSlotCount || want > 64 || (used & (1UL << (want - 1))) != 0)) want = 0;
                if (want > 0) used |= 1UL << (want - 1);
                if (want != p.SpawnPick) { p.SpawnPick = want; _players[id] = p; }
            }
        }

        private void ClearSpawnPicks()
        {
            var ids = new List<int>(_players.Keys);
            foreach (int id in ids)
            {
                var p = _players[id];
                if (p.SpawnPick == 0) continue;
                p.SpawnPick = 0;
                _players[id] = p;
            }
        }

        /// <summary>호스트 쪽 <c>NormalizeColorAssignments</c> 와 같은 규칙 — 유효·중복 없는 색 유지, 관전자는 비움, 빈 사람은 가장 낮은 빈 칸.</summary>
        private void NormalizeColors()
        {
            int count = _colorCount;
            ulong used = 0;
            var ids = new List<int>(_players.Keys);   // 로비에서만 — 핫패스 아님
            foreach (int id in ids)
            {
                var p = _players[id];
                int want = p.IsObserver ? -1 : p.ColorIndex;
                if (want >= 0 && want < count && (used & (1UL << want)) == 0) used |= 1UL << want;
                else want = -1;
                if (want != p.ColorIndex) { p.ColorIndex = want; _players[id] = p; }
            }
            foreach (int id in ids)
            {
                var p = _players[id];
                if (p.IsObserver || p.ColorIndex >= 0) continue;
                for (int c = 0; c < count; c++)
                {
                    if ((used & (1UL << c)) != 0) continue;
                    used |= 1UL << c;
                    p.ColorIndex = c;
                    _players[id] = p;
                    break;
                }
            }
        }

        // ──────────────────────────────────────────────────────────────
        // 게임 중 — 중계 (내용 해석 없음)
        // ──────────────────────────────────────────────────────────────

        /// <summary>메시지에 적힌 PlayerId 가 보낸 사람 것인가. 아니면 버린다(다른 사람 입력을 흉내 낼 수 없게) — 종류·사람마다 한 번만 경고.</summary>
        private bool IsFromSender(int peerId, int claimedPlayerId, MessageType type)
        {
            if (_peerToPlayer.TryGetValue(peerId, out int sender) && sender == claimedPlayerId) return true;
            if (_spoofLogged.Add(peerId * 256 + (int)type))
                Warn($"{type} 버림 — 보낸 사람 {(_peerToPlayer.TryGetValue(peerId, out int s) ? s : -1)} 이 player={claimedPlayerId} 로 보냄");
            return false;
        }

        private void HandleTickInput(int peerId, NetDataReader reader)
        {
            if (State != RoomState.InGame) return;
            var msg = MessageSerializer.ReadData<TickInputMessage>(reader);
            if (!IsFromSender(peerId, msg.PlayerId, MessageType.TickInput)) return;

            QueueRelay(peerId, MessageType.TickInput, msg);   // [H3-DSe] 묶음 전송 — Update() 가 10ms 마다 내보낸다
        }

        private void HandleDesyncStateReport(int peerId, NetDataReader reader)
        {
            if (State != RoomState.InGame) return;
            var msg = MessageSerializer.ReadData<DesyncStateReportMessage>(reader);
            if (!IsFromSender(peerId, msg.PlayerId, MessageType.DesyncStateReport)) return;

            var writer = _transport.GetWriter();
            MessageSerializer.WriteMessage(writer, MessageType.DesyncStateReport, msg);
            SendAllExcept(writer, peerId);
        }

        /// <summary>
        /// 상태 해시 — 넘기고, 틱별로 모아 비교한다. 서버는 시뮬을 돌리지 않아 자기 해시가 없으므로 <b>클라끼리</b> 대조한다.
        /// 기대 수 = 접속한 사람 수(AI 제외, 관전 포함) — 클라 <c>HashParticipantCount</c> 와 같은 기준.
        /// 어긋나면 가장 많은 쪽을 기준으로 다른 사람 목록을 desync 알림에 싣는다.
        /// </summary>
        private void HandleStateHash(int peerId, NetDataReader reader)
        {
            if (State != RoomState.InGame) return;
            var msg = MessageSerializer.ReadData<StateHashMessage>(reader);
            if (!IsFromSender(peerId, msg.PlayerId, MessageType.StateHash)) return;

            QueueRelay(peerId, MessageType.StateHash, msg);   // [H3-DSe] 묶음 전송

            if (!_hashTally.TryGetValue(msg.Tick, out var list))
            {
                list = new List<KeyValuePair<int, uint>>(4);
                _hashTally[msg.Tick] = list;
            }
            foreach (var kv in list) if (kv.Key == msg.PlayerId) return;   // 같은 틱 중복 제출 무시
            list.Add(new KeyValuePair<int, uint>(msg.PlayerId, msg.Hash));

            int participants = 0;
            foreach (var p in _players.Values) if (!p.IsNonPlayer) participants++;
            if (list.Count >= participants) CompareHashes(msg.Tick, list);

            PruneHashTally(msg.Tick);
        }

        private void CompareHashes(int tick, List<KeyValuePair<int, uint>> list)
        {
            _hashTally.Remove(tick);

            bool same = true;
            for (int i = 1; i < list.Count; i++) if (list[i].Value != list[0].Value) { same = false; break; }
            if (same) return;

            // 가장 많은 해시를 기준으로 삼는다 (동률이면 먼저 온 쪽)
            uint majority = list[0].Value;
            int best = 0;
            foreach (var a in list)
            {
                int c = 0;
                foreach (var b in list) if (b.Value == a.Value) c++;
                if (c > best) { best = c; majority = a.Value; }
            }
            var mismatched = new List<int>();
            foreach (var kv in list) if (kv.Value != majority) mismatched.Add(kv.Key);

            Warn($"DESYNC tick={tick} 어긋난 player=[{string.Join(",", mismatched)}] (제출 {list.Count})");
            if (_desyncNoticesSent >= MaxDesyncNotices) return;
            _desyncNoticesSent++;

            var writer = _transport.GetWriter();
            MessageSerializer.WriteMessage(writer, MessageType.DesyncDetected,
                new DesyncDetectedMessage { Tick = tick, MismatchedPlayers = mismatched.ToArray() });
            SendAll(writer);

            if (_config.EnableGradedDesyncRecovery && TryGetPeerForPlayer(_roomMasterId, out int masterPeer))
            {
                for (int i = 0; i < mismatched.Count; i++)
                {
                    int targetPid = mismatched[i];
                    if (targetPid == _roomMasterId) continue;
                    var decision = _desyncRecovery.Evaluate(targetPid, tick);
                    if (decision == DesyncRecoveryLadder.Decision.RequestSnapshotRecovery)
                    {
                        var reqWriter = _transport.GetWriter();
                        MessageSerializer.WriteMessage(reqWriter, MessageType.SnapshotRequest, new SnapshotRequestMessage
                        {
                            TargetPlayerId = targetPid,
                            Reason = (byte)SnapshotRequestReason.DesyncRecovery,
                            RequestedTick = tick,
                        });
                        _transport.SendTo(masterPeer, reqWriter, Reliable);
                        Log($"단계적 Desync 복구 요청 → master={_roomMasterId}, target={targetPid}, tick={tick}");
                    }
                    else if (decision == DesyncRecoveryLadder.Decision.EscalateTerminal)
                    {
                        Warn($"Desync 복구 횟수 초과(영구 불일치) target={targetPid} tick={tick}");
                    }
                }
            }
        }

        private void HandleInGameLateJoin(int peerId, JoinRequestMessage request)
        {
            if (request.ProtocolVersion != NetworkConst.ProtocolVersion)
            {
                Reject(peerId, request.PlayerName, $"프로토콜 불일치 — 서버 {NetworkConst.ProtocolVersion} / 참가자 {request.ProtocolVersion}", JoinRejectCode.ProtocolMismatch);
                return;
            }

            string steamId = null;
            if (_config.JoinSecret != null)
            {
                var tr = JoinToken.Verify(_config.JoinSecret, _config.RoomId, request.JoinToken,
                                          DateTimeOffset.UtcNow.ToUnixTimeSeconds(), out steamId);
                if (tr != JoinToken.Result.Ok)
                {
                    Reject(peerId, request.PlayerName, $"입장 토큰 {tr}", JoinRejectCode.AuthFailed);
                    return;
                }
                if (_steamIdOfPlayer.ContainsValue(steamId))
                {
                    Reject(peerId, request.PlayerName, $"같은 계정이 이미 입장해 있음", JoinRejectCode.AuthFailed);
                    return;
                }
            }

            string key = !string.IsNullOrEmpty(steamId) ? ("steam:" + steamId) : ("name:" + (request.PlayerName ?? ""));
            bool isReconnect = _disconnectedInGame.TryGetValue(key, out var restoredInfo);
            int assignedId;
            PlayerInfo info;
            if (isReconnect)
            {
                _disconnectedInGame.Remove(key);
                assignedId = restoredInfo.PlayerId;
                info = restoredInfo;
                info.IsHost = false;
            }
            else
            {
                assignedId = _nextPlayerId++;
                info = new PlayerInfo
                {
                    PlayerId = assignedId,
                    PlayerName = string.IsNullOrWhiteSpace(request.PlayerName) ? $"Observer{assignedId}" : request.PlayerName.Trim(),
                    IsReady = true,
                    IsHost = false,
                    TeamId = 0,
                    Faction = DefaultFaction,
                    IsObserver = true,
                    IsNonPlayer = false,
                };
            }

            _pendingSince.Remove(peerId);
            _peerToPlayer[peerId] = assignedId;
            _players[assignedId] = info;
            if (!string.IsNullOrEmpty(steamId)) _steamIdOfPlayer[assignedId] = steamId;

            var joinWriter = _transport.GetWriter();
            MessageSerializer.WriteMessage(joinWriter, MessageType.JoinResponse, new JoinResponseMessage
            {
                Accepted = true,
                PlayerId = assignedId,
                RejectReason = "",
                RejectCode = (int)JoinRejectCode.None,
                IsDedicatedServer = true,
            });
            _transport.SendTo(peerId, joinWriter, Reliable);

            var startWriter = _transport.GetWriter();
            MessageSerializer.WriteMessage(startWriter, MessageType.GameStart, _lastGameStart);
            _transport.SendTo(peerId, startWriter, Reliable);

            BroadcastPlayerList();

            if (TryGetPeerForPlayer(_roomMasterId, out int masterPeer))
            {
                var reqWriter = _transport.GetWriter();
                MessageSerializer.WriteMessage(reqWriter, MessageType.SnapshotRequest, new SnapshotRequestMessage
                {
                    TargetPlayerId = assignedId,
                    Reason = (byte)(isReconnect ? SnapshotRequestReason.Reconnect : SnapshotRequestReason.LateJoinObserver),
                    RequestedTick = 0,
                });
                _transport.SendTo(masterPeer, reqWriter, Reliable);
            }

            Log($"{(isReconnect ? "재접속" : "중도 관전")} 입장 승인 player={assignedId} '{info.PlayerName}' → 스냅샷 요청 전달");
        }

        private void HandleSnapshotRequest(int peerId, NetDataReader reader)
        {
            if (State != RoomState.InGame || !_peerToPlayer.TryGetValue(peerId, out int senderPid)) return;
            var msg = MessageSerializer.ReadData<SnapshotRequestMessage>(reader);
            if (msg.TargetPlayerId <= 0) msg.TargetPlayerId = senderPid;
            if (TryGetPeerForPlayer(_roomMasterId, out int masterPeer) && masterPeer != peerId)
            {
                var w = _transport.GetWriter();
                MessageSerializer.WriteMessage(w, MessageType.SnapshotRequest, msg);
                _transport.SendTo(masterPeer, w, Reliable);
            }
        }

        private void HandleSnapshotChunk(int peerId, NetDataReader reader)
        {
            if (State != RoomState.InGame || !_peerToPlayer.TryGetValue(peerId, out int senderPid)) return;
            if (senderPid != _roomMasterId) return; // 권위 스냅샷은 방장만 전송 허용
            var msg = MessageSerializer.ReadData<SnapshotChunkMessage>(reader);
            if (TryGetPeerForPlayer(msg.TargetPlayerId, out int targetPeer))
            {
                var w = _transport.GetWriter();
                MessageSerializer.WriteMessage(w, MessageType.SnapshotChunk, msg);
                _transport.SendTo(targetPeer, w, Reliable);
            }
        }

        private void HandleSnapshotAck(int peerId, NetDataReader reader)
        {
            if (State != RoomState.InGame || !_peerToPlayer.TryGetValue(peerId, out int senderPid)) return;
            var msg = MessageSerializer.ReadData<SnapshotAckMessage>(reader);
            msg.TargetPlayerId = senderPid;
            Log($"스냅샷 복구 응답 player={senderPid} transfer={msg.TransferId} tick={msg.RestoredTick} ok={msg.Success}");
            if (TryGetPeerForPlayer(_roomMasterId, out int masterPeer) && masterPeer != peerId)
            {
                var w = _transport.GetWriter();
                MessageSerializer.WriteMessage(w, MessageType.SnapshotAck, msg);
                _transport.SendTo(masterPeer, w, Reliable);
            }
        }

        private bool TryGetPeerForPlayer(int playerId, out int peerId)
        {
            foreach (var kv in _peerToPlayer)
            {
                if (kv.Value == playerId) { peerId = kv.Key; return true; }
            }
            peerId = -1;
            return false;
        }

        /// <summary>오래된 미완성 묶음을 버린다 — 나간 사람 · 해시를 안 보내는 클라 때문에 끝없이 쌓이지 않게.</summary>
        private void PruneHashTally(int latestTick)
        {
            while (_hashTally.Count > 0)
            {
                int oldest = -1;
                foreach (var k in _hashTally.Keys) { oldest = k; break; }
                if (latestTick - oldest <= HashTallyWindowTicks) break;
                _hashTally.Remove(oldest);
            }
        }

        // ──────────────────────────────────────────────────────────────
        // 채팅 — 규칙은 P2P 호스트(ChatService.HandleChatMessage · RouteAsHost)와 같다
        // ──────────────────────────────────────────────────────────────

        private void HandleChat(int peerId, NetDataReader reader)
        {
            var msg = MessageSerializer.ReadData<ChatMessage>(reader);

            // 클라가 적어 보낸 PlayerId 를 믿지 않는다 — 접속으로 되짚어 덮어쓴다(남의 이름 · 남의 팀 채널 차단).
            if (!_peerToPlayer.TryGetValue(peerId, out int sender)) return;
            msg.PlayerId = sender;

            if (!CheckChatRate(sender)) return;

            // 보내는 쪽에서도 가리지만 다시 가린다 — 클라 코드를 고친 사람이 그 단계를 뺄 수 있다.
            string clean = ChatText.Sanitize(_chatBuffer, msg.Message, maskProfanity: true);
            if (string.IsNullOrEmpty(clean)) return;
            msg.Message = clean;

            var scope = (ChatScope)msg.Scope;
            switch (scope)
            {
                case ChatScope.All:
                {
                    var writer = _transport.GetWriter();
                    MessageSerializer.WriteMessage(writer, MessageType.Chat, msg);
                    SendAllExcept(writer, peerId);   // 보낸 사람은 자기 화면에 이미 띄웠다
                    return;
                }

                case ChatScope.Whisper:
                {
                    if (!_players.TryGetValue(msg.TargetPlayerId, out var target) || target.IsNonPlayer
                        || !TryGetPeer(msg.TargetPlayerId, out int targetPeer))
                    {
                        SendWhisperFailedNotice(peerId, msg.TargetPlayerId);
                        return;
                    }
                    var writer = _transport.GetWriter();
                    MessageSerializer.WriteMessage(writer, MessageType.Chat, msg);
                    SendOne(targetPeer, writer);
                    return;
                }

                case ChatScope.Team:
                {
                    if (!TryGetChatChannel(sender, out int senderChannel)) return;
                    var writer = _transport.GetWriter();
                    MessageSerializer.WriteMessage(writer, MessageType.Chat, msg);
                    foreach (var kv in _peerToPlayer)
                    {
                        if (kv.Value == sender) continue;
                        if (!TryGetChatChannel(kv.Value, out int channel) || channel != senderChannel) continue;
                        SendOne(kv.Key, writer);
                    }
                    return;
                }

                default:
                    // 시스템 줄은 네트워크로 오갈 수 없다 — 온다면 위조 시도다.
                    return;
            }
        }

        /// <summary>팀 채팅 채널 — 관전자는 관전자끼리, 게임 중엔 시작 명부의 팀, 로비에선 로비 팀.</summary>
        private bool TryGetChatChannel(int playerId, out int channel)
        {
            if (!_players.TryGetValue(playerId, out var info)) { channel = 0; return false; }
            if (info.IsObserver) { channel = ObserverChatChannel; return true; }
            if (State == RoomState.InGame && _gameTeams.TryGetValue(playerId, out int team)) { channel = team; return true; }
            channel = info.TeamId;
            return true;
        }

        private bool TryGetPeer(int playerId, out int peerId)
        {
            foreach (var kv in _peerToPlayer)
                if (kv.Value == playerId) { peerId = kv.Key; return true; }
            peerId = -1;
            return false;
        }

        private bool CheckChatRate(int playerId)
        {
            double now = _clock.Elapsed.TotalSeconds;
            if (_lastChatSec.TryGetValue(playerId, out double last) && now - last < ChatMinIntervalSec) return false;
            _lastChatSec[playerId] = now;
            return true;
        }

        /// <summary>
        /// 귓속말 전달 실패 알림 — 보낸 사람에게만. 형식: <c>PlayerId = -1 · Scope = Whisper · TargetPlayerId = 못 꽂은 대상</c>.
        /// 받는 클라(<c>ChatService</c>)가 자기 언어 문장으로 시스템 줄을 만든다(서버는 문장 표가 없다). P2P 호스트도 같은 형식을 쓴다.
        /// </summary>
        private void SendWhisperFailedNotice(int senderPeerId, int targetPlayerId)
        {
            var writer = _transport.GetWriter();
            MessageSerializer.WriteMessage(writer, MessageType.Chat, new ChatMessage
            {
                PlayerId = -1,
                Message = string.Empty,
                Scope = (byte)ChatScope.Whisper,
                TargetPlayerId = targetPlayerId,
            });
            SendOne(senderPeerId, writer);
        }

        // ──────────────────────────────────────────────────────────────

        private static void Log(string m) => KitLog.Info(LogCategory.Transport, "[ServerRoom] " + m);
        private static void Warn(string m) => KitLog.Warning(LogCategory.Transport, "[ServerRoom] " + m);
        private static void Error(string m) => KitLog.Error(LogCategory.Transport, "[ServerRoom] " + m);
    }
}
