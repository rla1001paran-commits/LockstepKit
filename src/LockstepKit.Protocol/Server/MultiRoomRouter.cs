using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Security.Cryptography;
using LiteNetLib;
using LiteNetLib.Utils;
using LockstepKit.Core;
using LockstepKit.Protocol.Messages;
using LockstepKit.Protocol.Transport;

namespace LockstepKit.Protocol.Server
{
    /// <summary>멀티룸 중계 라우터 설정.</summary>
    public sealed class MultiRoomRouterConfig
    {
        /// <summary>동시에 유지할 수 있는 최대 방 수.</summary>
        public int MaxRooms = 200;
        /// <summary>입장 토큰 유효 시간(초).</summary>
        public int TokenTtlSec = 120;
        /// <summary>방 배정(JoinRequest) 없이 연결만 유지할 수 있는 최대 시간(초).</summary>
        public double UnassignedTimeoutSec = 10;
        /// <summary>입장 거절 응답 전송 후 강제 연결 해제까지 유예 시간(초).</summary>
        public double RejectKickDelaySec = 3;
        /// <summary>로비에서 사람이 전원 나간 뒤 방을 회수하기까지 유예 시간(초). 0이면 즉시 유지.</summary>
        public double EmptyLobbyExitSec = 60;
        /// <summary>방 생성 후 아무도 입장하지 않을 때 자동 회수 시간(초). 0이면 끄기.</summary>
        public double NoJoinExitSec = 120;
        /// <summary>방 최대 생존 시간(초, 기본 4시간). 0이면 끄기.</summary>
        public double MaxRoomLifetimeSec = 14400;
        /// <summary>개발용 시드 허용 여부.</summary>
        public bool AllowClientSeed;
    }

    /// <summary>공개 방 목록 조회 항목.</summary>
    public sealed class PublicRoomSummary
    {
        public string RoomId { get; set; }
        public string RoomName { get; set; }
        public string GameVersion { get; set; }
        public bool HasPassword { get; set; }
        public bool InGame { get; set; }
        public int ConnectedCount { get; set; }
        public int MaxPlayers { get; set; }
        public long CreatedAtUnix { get; set; }
    }

    /// <summary>방 생성/참가 토큰 발급 결과.</summary>
    public struct RoomAllocationResult
    {
        public bool Ok;
        public int StatusCode;
        public string Error;
        public string RoomId;
        public string Token;

        public static RoomAllocationResult Success(string roomId, string token) => new RoomAllocationResult
        {
            Ok = true,
            StatusCode = 200,
            RoomId = roomId,
            Token = token,
        };

        public static RoomAllocationResult Fail(int statusCode, string error) => new RoomAllocationResult
        {
            Ok = false,
            StatusCode = statusCode,
            Error = error,
        };
    }

    /// <summary>
    /// 단일 <see cref="ITransport"/>(예: UDP 포트 1개) 위에서 여러 <see cref="ServerRoom"/>을 동시에
    /// 중계하는 멀티룸 라우터.
    /// <para>
    /// - 최초 접속한 피어는 <see cref="MessageType.JoinRequest"/>의 <see cref="JoinToken"/>에서 <c>roomId</c>를 읽어 해당 방에 라우팅합니다.<br/>
    /// - 실제 HMAC-SHA256 서명·만료·비밀번호·버전 검증은 각 <see cref="ServerRoom"/>이 그대로 수행합니다.<br/>
    /// - 방별 예외를 격리(<c>try/catch</c>)하여 한 방의 오류가 다른 방이나 서버 전체를 멈추지 않게 합니다.
    /// </para>
    /// </summary>
    public sealed class MultiRoomRouter : IDisposable
    {
        private sealed class ManagedRoom
        {
            public string RoomId;
            public string RoomName;
            public string GameVersion;
            public bool HasPassword;
            public bool IsPublic;
            public byte[] JoinSecret;
            public VirtualRoomTransport Transport;
            public ServerRoom Room;
            public double CreatedAtSec;
            public long CreatedAtUnix;
            public bool EverJoined;
            public double? EmptySinceSec;
            public bool MarkedForRemoval;
            public string RemovalReason;
        }

        private readonly object _sync = new object();
        private readonly ITransport _transport;
        private readonly IPeerControl _peerControl;
        private readonly MultiRoomRouterConfig _config;
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        private readonly Dictionary<string, ManagedRoom> _rooms = new Dictionary<string, ManagedRoom>(StringComparer.Ordinal);
        private readonly Dictionary<int, string> _peerToRoom = new Dictionary<int, string>();
        private readonly Dictionary<int, double> _unassignedSince = new Dictionary<int, double>();
        private readonly Dictionary<int, double> _kickAt = new Dictionary<int, double>();

        private readonly List<int> _duePeers = new List<int>(16);
        private readonly List<string> _dueRooms = new List<string>(16);
        private readonly List<int> _roomPeerBuf = new List<int>(16);

        private bool _draining;
        private bool _disposed;
        private long _totalCreated;

        public MultiRoomRouter(ITransport sharedTransport, MultiRoomRouterConfig config = null)
        {
            _transport = sharedTransport ?? throw new ArgumentNullException(nameof(sharedTransport));
            _peerControl = sharedTransport as IPeerControl;
            _config = config ?? new MultiRoomRouterConfig();

            _transport.PeerConnected += OnPeerConnected;
            _transport.PeerDisconnected += OnPeerDisconnected;
            _transport.DataReceived += OnDataReceived;
        }

        public int RoomCount { get { lock (_sync) return _rooms.Count; } }
        public int MaxRooms => _config.MaxRooms;
        public int ConnectedPeersCount => _transport.ConnectedPeersCount;
        public long TotalCreated { get { lock (_sync) return _totalCreated; } }
        public bool Draining { get { lock (_sync) return _draining; } }

        public void SetDraining(bool draining)
        {
            lock (_sync)
            {
                _draining = draining;
                KitLog.Info(LogCategory.Transport, $"[RelayRouter] 드레인 모드 = {(draining ? "ON" : "OFF")}");
            }
        }

        /// <summary>새 방을 생성하고 방장 입장 토큰을 발급합니다.</summary>
        public RoomAllocationResult CreateRoom(
            string accountId,
            string gameVersion = "",
            string password = "",
            string roomName = "",
            bool isPublic = true)
        {
            if (string.IsNullOrEmpty(accountId))
                return RoomAllocationResult.Fail(400, "invalid_account");

            lock (_sync)
            {
                if (_draining)
                    return RoomAllocationResult.Fail(503, "draining");
                if (_rooms.Count >= _config.MaxRooms)
                    return RoomAllocationResult.Fail(503, "room_capacity_full");

                string roomId = GenerateRoomId();
                byte[] secret = JoinToken.NewSecret();
                var vTransport = new VirtualRoomTransport(_transport);
                var room = new ServerRoom(vTransport, new ServerRoomConfig
                {
                    Password = password ?? "",
                    GameVersion = gameVersion ?? "",
                    AllowClientSeed = _config.AllowClientSeed,
                    JoinSecret = secret,
                    RoomId = roomId,
                    ReservedMasterSteamId = accountId,
                });

                double nowSec = _clock.Elapsed.TotalSeconds;
                var managed = new ManagedRoom
                {
                    RoomId = roomId,
                    RoomName = string.IsNullOrWhiteSpace(roomName) ? $"Room-{roomId}" : roomName.Trim(),
                    GameVersion = gameVersion ?? "",
                    HasPassword = !string.IsNullOrEmpty(password),
                    IsPublic = isPublic,
                    JoinSecret = secret,
                    Transport = vTransport,
                    Room = room,
                    CreatedAtSec = nowSec,
                    CreatedAtUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                };

                room.LobbyOccupied += () =>
                {
                    managed.EverJoined = true;
                    managed.EmptySinceSec = null;
                };
                room.LobbyEmptied += () =>
                {
                    if (_config.EmptyLobbyExitSec > 0)
                        managed.EmptySinceSec = _clock.Elapsed.TotalSeconds;
                };
                room.RoomEmptyAfterGame += () =>
                {
                    managed.MarkedForRemoval = true;
                    managed.RemovalReason = "게임 종료 후 전원 퇴장";
                };

                _rooms[roomId] = managed;
                _totalCreated++;

                long exp = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + _config.TokenTtlSec;
                string token = JoinToken.Create(secret, roomId, accountId, exp);
                KitLog.Info(LogCategory.Transport, $"[RelayRouter] 방 생성 room={roomId} owner={accountId} public={isPublic} (총 {_rooms.Count}/{_config.MaxRooms})");
                return RoomAllocationResult.Success(roomId, token);
            }
        }

        /// <summary>기존 방에 참가하기 위한 입장 토큰을 발급합니다.</summary>
        public RoomAllocationResult IssueJoinToken(string roomId, string accountId)
        {
            if (string.IsNullOrEmpty(roomId) || string.IsNullOrEmpty(accountId))
                return RoomAllocationResult.Fail(400, "bad_request");

            lock (_sync)
            {
                if (!_rooms.TryGetValue(roomId, out var managed) || managed.MarkedForRemoval)
                    return RoomAllocationResult.Fail(404, "room_not_found");

                long exp = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + _config.TokenTtlSec;
                string token = JoinToken.Create(managed.JoinSecret, roomId, accountId, exp);
                return RoomAllocationResult.Success(roomId, token);
            }
        }

        /// <summary>공개 방 목록 스냅샷을 반환합니다 (로비 브라우저용).</summary>
        public PublicRoomSummary[] ListPublicRooms(bool includeInGame = false)
        {
            lock (_sync)
            {
                var list = new List<PublicRoomSummary>(_rooms.Count);
                foreach (var kv in _rooms)
                {
                    var m = kv.Value;
                    if (m.MarkedForRemoval || !m.IsPublic) continue;
                    bool inGame = m.Room.State == ServerRoom.RoomState.InGame;
                    if (inGame && !includeInGame) continue;
                    list.Add(ToSummary(m));
                }
                return list.ToArray();
            }
        }

        /// <summary>관리자용 전체 방 목록 스냅샷을 반환합니다.</summary>
        public PublicRoomSummary[] ListAllRooms()
        {
            lock (_sync)
            {
                var list = new List<PublicRoomSummary>(_rooms.Count);
                foreach (var kv in _rooms)
                    list.Add(ToSummary(kv.Value));
                return list.ToArray();
            }
        }

        /// <summary>특정 방을 강제 종료하고 접속자를 정리합니다.</summary>
        public bool CloseRoom(string roomId, string reason = "관리자 요청")
        {
            lock (_sync)
            {
                if (!_rooms.TryGetValue(roomId, out var managed)) return false;
                RemoveRoomInternal(managed, reason);
                return true;
            }
        }

        /// <summary>전송 계층 Poll + 모든 방 Update + 타임아웃/빈 방 정리를 수행합니다. (메인 루프에서 호출)</summary>
        public void PollAndUpdate()
        {
            lock (_sync)
            {
                if (_disposed) return;

                // 1) 공유 소켓 이벤트 수신 (콜백도 같은 스레드에서 _sync 재진입)
                _transport.Poll();

                double now = _clock.Elapsed.TotalSeconds;

                // 2) 미배정 타임아웃 / 거절 유예 만료 피어 끊기
                if (_peerControl != null)
                {
                    _duePeers.Clear();
                    foreach (var kv in _unassignedSince)
                        if (now - kv.Value >= _config.UnassignedTimeoutSec) _duePeers.Add(kv.Key);
                    for (int i = 0; i < _duePeers.Count; i++)
                    {
                        int pid = _duePeers[i];
                        _unassignedSince.Remove(pid);
                        _peerControl.DisconnectPeer(pid);
                    }

                    _duePeers.Clear();
                    foreach (var kv in _kickAt)
                        if (now >= kv.Value) _duePeers.Add(kv.Key);
                    for (int i = 0; i < _duePeers.Count; i++)
                    {
                        int pid = _duePeers[i];
                        _kickAt.Remove(pid);
                        _peerControl.DisconnectPeer(pid);
                    }
                }

                // 3) 방별 Update (예외 격리) 및 수명 만료 검사
                _dueRooms.Clear();
                foreach (var kv in _rooms)
                {
                    var m = kv.Value;
                    try
                    {
                        m.Room.Update();
                    }
                    catch (Exception ex)
                    {
                        KitLog.Error(LogCategory.Transport, $"[RelayRouter] 방 {m.RoomId} Update 예외 — 방만 격리 종료: {ex.Message}");
                        m.MarkedForRemoval = true;
                        m.RemovalReason = "내부 예외 격리";
                    }

                    if (!m.MarkedForRemoval)
                    {
                        if (_config.EmptyLobbyExitSec > 0 && m.EmptySinceSec.HasValue && now - m.EmptySinceSec.Value >= _config.EmptyLobbyExitSec)
                        {
                            m.MarkedForRemoval = true;
                            m.RemovalReason = $"빈 로비 {_config.EmptyLobbyExitSec}초 초과";
                        }
                        else if (_config.NoJoinExitSec > 0 && !m.EverJoined && now - m.CreatedAtSec >= _config.NoJoinExitSec)
                        {
                            m.MarkedForRemoval = true;
                            m.RemovalReason = $"미입장 {_config.NoJoinExitSec}초 초과";
                        }
                        else if (_config.MaxRoomLifetimeSec > 0 && now - m.CreatedAtSec >= _config.MaxRoomLifetimeSec)
                        {
                            m.MarkedForRemoval = true;
                            m.RemovalReason = $"최대 생존 시간 {_config.MaxRoomLifetimeSec}초 초과";
                        }
                    }

                    if (m.MarkedForRemoval)
                        _dueRooms.Add(m.RoomId);
                }

                for (int i = 0; i < _dueRooms.Count; i++)
                {
                    if (_rooms.TryGetValue(_dueRooms[i], out var m))
                        RemoveRoomInternal(m, m.RemovalReason ?? "정리");
                }
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
                _transport.PeerConnected -= OnPeerConnected;
                _transport.PeerDisconnected -= OnPeerDisconnected;
                _transport.DataReceived -= OnDataReceived;

                _dueRooms.Clear();
                foreach (var id in _rooms.Keys) _dueRooms.Add(id);
                for (int i = 0; i < _dueRooms.Count; i++)
                {
                    if (_rooms.TryGetValue(_dueRooms[i], out var m))
                        RemoveRoomInternal(m, "서버 종료");
                }
            }
        }

        // ── 공유 소켓 이벤트 핸들러 ──

        private void OnPeerConnected(int peerId)
        {
            lock (_sync)
            {
                _unassignedSince[peerId] = _clock.Elapsed.TotalSeconds;
            }
        }

        private void OnPeerDisconnected(int peerId, string reason)
        {
            lock (_sync)
            {
                _unassignedSince.Remove(peerId);
                _kickAt.Remove(peerId);

                if (_peerToRoom.TryGetValue(peerId, out string roomId))
                {
                    _peerToRoom.Remove(peerId);
                    if (_rooms.TryGetValue(roomId, out var managed))
                    {
                        try { managed.Transport.DispatchPeerDisconnected(peerId, reason); }
                        catch (Exception ex)
                        {
                            KitLog.Error(LogCategory.Transport, $"[RelayRouter] 방 {roomId} Disconnect 예외: {ex.Message}");
                        }
                    }
                }
            }
        }

        private void OnDataReceived(int peerId, NetDataReader reader)
        {
            lock (_sync)
            {
                // 이미 방에 배정된 피어 → 해당 방으로 즉시 전달
                if (_peerToRoom.TryGetValue(peerId, out string roomId))
                {
                    if (_rooms.TryGetValue(roomId, out var managed) && !managed.MarkedForRemoval)
                    {
                        try
                        {
                            managed.Transport.DispatchDataReceived(peerId, reader);
                        }
                        catch (Exception ex)
                        {
                            KitLog.Error(LogCategory.Transport, $"[RelayRouter] 방 {roomId} 패킷 처리 예외 — 방 격리 종료: {ex.Message}");
                            managed.MarkedForRemoval = true;
                            managed.RemovalReason = "패킷 처리 예외 격리";
                        }
                    }
                    return;
                }

                // 미배정 피어: 첫 패킷은 반드시 JoinRequest + 유효한 roomId가 담긴 JoinToken이어야 한다
                if (reader.AvailableBytes <= 0) return;
                int startPos = reader.Position;
                int totalLen = reader.AvailableBytes;
                byte[] rawCopy = new byte[totalLen];
                Buffer.BlockCopy(reader.RawData, startPos, rawCopy, 0, totalLen);

                MessageType msgType;
                JoinRequestMessage joinReq;
                try
                {
                    msgType = MessageSerializer.ReadMessageType(reader);
                    if (msgType != MessageType.JoinRequest)
                    {
                        RejectUnassigned(peerId, JoinRejectCode.AuthFailed, "입장 요청이 먼저 필요합니다.");
                        return;
                    }
                    joinReq = MessageSerializer.ReadData<JoinRequestMessage>(reader);
                }
                catch (Exception)
                {
                    RejectUnassigned(peerId, JoinRejectCode.AuthFailed, "잘못된 입장 요청 형식입니다.");
                    return;
                }

                if (!JoinToken.TryPeekRoomId(joinReq.JoinToken, out string targetRoomId) ||
                    !_rooms.TryGetValue(targetRoomId, out var targetRoom) ||
                    targetRoom.MarkedForRemoval)
                {
                    RejectUnassigned(peerId, JoinRejectCode.AuthFailed, "방을 찾을 수 없거나 입장 토큰이 유효하지 않습니다.");
                    return;
                }

                // 방에 피어 바인딩 후 원본 패킷을 그대로 ServerRoom에 재생 전달 (HMAC 서명·비밀번호·버전 검증은 ServerRoom이 수행)
                _unassignedSince.Remove(peerId);
                _peerToRoom[peerId] = targetRoomId;

                try
                {
                    targetRoom.Transport.DispatchPeerConnected(peerId);
                    var replayReader = new NetDataReader(rawCopy, 0, rawCopy.Length);
                    targetRoom.Transport.DispatchDataReceived(peerId, replayReader);
                }
                catch (Exception ex)
                {
                    KitLog.Error(LogCategory.Transport, $"[RelayRouter] 방 {targetRoomId} 입장 전달 예외: {ex.Message}");
                    _peerToRoom.Remove(peerId);
                    RejectUnassigned(peerId, JoinRejectCode.AuthFailed, "방 입장 처리 중 오류가 발생했습니다.");
                }
            }
        }

        private void RejectUnassigned(int peerId, JoinRejectCode code, string reason)
        {
            var writer = _transport.GetWriter();
            MessageSerializer.WriteMessage(writer, MessageType.JoinResponse, new JoinResponseMessage
            {
                Accepted = false,
                PlayerId = -1,
                RejectCode = (int)code,
                RejectReason = reason,
                IsDedicatedServer = true,
            });
            _transport.SendTo(peerId, writer, DeliveryMethod.ReliableOrdered);
            _unassignedSince.Remove(peerId);
            _kickAt[peerId] = _clock.Elapsed.TotalSeconds + _config.RejectKickDelaySec;
        }

        private void RemoveRoomInternal(ManagedRoom managed, string reason)
        {
            if (!_rooms.Remove(managed.RoomId)) return;

            managed.Transport.CopyPeerIdsTo(_roomPeerBuf);
            for (int i = 0; i < _roomPeerBuf.Count; i++)
                _peerToRoom.Remove(_roomPeerBuf[i]);

            managed.Transport.Stop(disconnectPeers: true);
            KitLog.Info(LogCategory.Transport, $"[RelayRouter] 방 제거 room={managed.RoomId} 사유={reason} (남은 방 {_rooms.Count})");
        }

        private static PublicRoomSummary ToSummary(ManagedRoom m) => new PublicRoomSummary
        {
            RoomId = m.RoomId,
            RoomName = m.RoomName,
            GameVersion = m.GameVersion,
            HasPassword = m.HasPassword,
            InGame = m.Room.State == ServerRoom.RoomState.InGame,
            ConnectedCount = m.Room.ConnectedCount,
            MaxPlayers = NetworkConst.MaxPlayers,
            CreatedAtUnix = m.CreatedAtUnix,
        };

        private string GenerateRoomId()
        {
            byte[] buf = new byte[6];
            using (var rng = RandomNumberGenerator.Create())
            {
                for (int attempt = 0; attempt < 16; attempt++)
                {
                    rng.GetBytes(buf);
                    string id = BitConverter.ToString(buf).Replace("-", "").ToLowerInvariant();
                    if (!_rooms.ContainsKey(id)) return id;
                }
            }
            return Guid.NewGuid().ToString("N").Substring(0, 12);
        }
    }
}
