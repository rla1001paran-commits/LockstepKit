using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LockstepKit.Protocol.Server;   // JoinToken (게임 서버와 같은 원본 파일을 링크)

namespace LockstepKit.RoomAllocator
{
    /// <summary>배정 결과. 실패면 <see cref="Error"/> 와 HTTP 상태 코드. 성공이면 요청자(방장)의 입장 토큰 포함.</summary>
    public readonly record struct AllocateResult(bool Ok, string RoomId, int Port, string Token, int Status, string Error);

    /// <summary>
    /// 살아 있는 방(= 서버 프로세스) 목록과 포트 관리.
    ///
    /// <para><b>상태는 메모리 + 상태 파일 하나</b> — DB 없음. 관리자가 죽어도 이미 뜬 서버는 계속 돈다(판은 영향 없음).
    /// 살아 있는 방을 <see cref="StatePath"/> 에 적어 두고, 관리자가 다시 켜지면 <see cref="Recover"/> 가 아직 도는 서버를 다시 붙인다(11-25)
    /// → 목록 · 판 길이 상한 · 새 참가 토큰이 이어진다. 다시 붙인 방은 표준 입력 통로가 없어 회수는 강제 종료로만 하고,
    /// '빈 방' 상태는 서버가 직접 쓰는 방 로그의 '@state' 줄을 따라 읽는다.
    /// 상태 파일이 없거나 놓친 서버는 예전처럼 — 같은 포트로 띄우려 하면 서버가 '포트 열기 실패'(종료 코드 1)로 끝나므로
    /// 그 포트를 잠시 쉬게 하고 다음 포트로 넘어간다.</para>
    /// <para>🔑 상태 파일에는 방 비밀값(입장 토큰 서명 키)이 들어간다 — 퍼블리셔 키와 같은 장비 · 같은 권한으로 보호한다(로그 폴더 접근 제한).
    /// 방이 끝나면 파일에서도 빠진다.</para>
    ///
    /// <para><b>이상 종료한 서버를 다시 띄우지 않는다</b> — 판 상태를 저장하지 않아 다시 띄우면 빈 방이 된다.
    /// 포트만 거두고 로그에 남긴다(배포 명세서 §5.2).</para>
    /// </summary>
    public sealed class RoomTable
    {
        private sealed class Room
        {
            public string Id;
            public int Port;
            public string Requester;   // 방 만든 사람의 Steam ID (= 방장)
            public DateTime StartedUtc;
            public byte[] Secret;      // 입장 토큰 서명용 방 비밀값 — 서버에 표준 입력으로만 넘긴다
            public Process Proc;
            public readonly TaskCompletionSource<bool> Ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            public volatile string KillReason;   // 관리자가 끈 경우 사유 — 이상 종료와 구분한다
            public volatile string LastLine = "";
            /// <summary>로비에 있던 사람이 전원 나갔다(서버 '@state empty'). 빈 방은 방장의 계정당 방 수에서 뺀다.</summary>
            public volatile bool Empty;
            public Process Viewer;               // -showconsole: 방 로그를 보여 주는 콘솔 창
            public string LogPath;
            public DateTime ProcStartUtc;        // pid 재사용 구분용 — 재발견 때 같은 프로세스인지 대조
            /// <summary>관리자 재시작 후 다시 붙인 방 — 표준 입출력 통로가 없다(정상 종료 신호 불가 · 상태는 로그 파일에서).</summary>
            public bool Adopted;
            public long LogOffset;               // 재발견 방: 방 로그를 어디까지 읽었나
            public int ExitHandled;              // 종료 처리 한 번만 (이벤트 · 주기 점검 양쪽에서 올 수 있다)
        }

        /// <summary>상태 파일 한 줄 = 살아 있는 방 하나.</summary>
        private sealed class SavedRoom
        {
            public string Id { get; set; }
            public int Port { get; set; }
            public int Pid { get; set; }
            public string Requester { get; set; }
            public DateTime StartedUtc { get; set; }
            public DateTime ProcStartUtc { get; set; }
            public string Secret { get; set; }
            public string LogPath { get; set; }
            public bool Empty { get; set; }
        }

        /// <summary>기동 확인 대기 — 서버는 보통 1초 안에 '서버 시작 성공' 을 찍는다.</summary>
        private const int ReadyTimeoutMs = 5000;
        /// <summary>포트 열기에 실패한 포트를 쉬게 하는 시간(다른 프로그램 · 관리자 재시작 전 서버가 쓰는 중일 수 있다).</summary>
        private static readonly TimeSpan PortCooldown = TimeSpan.FromMinutes(1);
        /// <summary>한 요청에서 포트를 바꿔 시도하는 횟수.</summary>
        private const int MaxSpawnAttempts = 3;
        /// <summary>정상 종료 신호(stdin "stop") 후 이 시간 안에 안 꺼지면 강제로 끈다.</summary>
        private const int GracefulStopMs = 5000;

        /// <summary>재발견: 저장된 시작 시각과 실제 프로세스 시작 시각의 허용 차이(pid 재사용 구분).</summary>
        private static readonly TimeSpan ProcStartTolerance = TimeSpan.FromSeconds(2);

        private readonly AllocatorOptions _opt;
        private readonly Action<string> _log;
        private readonly object _lock = new object();
        private readonly object _stateLock = new object();
        private readonly Dictionary<string, Room> _rooms = new Dictionary<string, Room>();
        private readonly Dictionary<int, Room> _byPort = new Dictionary<int, Room>();
        private readonly Dictionary<int, DateTime> _portCooldownUntil = new Dictionary<int, DateTime>();
        private readonly Dictionary<string, Queue<DateTime>> _requestTimes = new Dictionary<string, Queue<DateTime>>();
        private int _nextPortCursor;

        public bool Draining { get; private set; }
        public int Allocated { get; private set; }
        public int AbnormalExits { get; private set; }

        public RoomTable(AllocatorOptions opt, Action<string> log)
        {
            _opt = opt;
            _log = log;
            _nextPortCursor = opt.PortFirst;
            Directory.CreateDirectory(Path.Combine(opt.LogDir, "rooms"));
            StatePath = Path.Combine(opt.LogDir, $"rooms_state_{ListenPort(opt.Listen)}.json");
        }

        /// <summary>살아 있는 방 목록 파일. HTTP 포트별로 따로 둔다 — 같은 폴더를 쓰는 관리자(시험용 등)끼리 덮어쓰지 않게.</summary>
        public string StatePath { get; }

        private static int ListenPort(string listen)
        {
            var m = System.Text.RegularExpressions.Regex.Match(listen ?? "", @":(\d+)/?$");
            return m.Success ? int.Parse(m.Groups[1].Value) : 0;
        }

        public int Count { get { lock (_lock) return _rooms.Count; } }
        public int Capacity => _opt.PortLast - _opt.PortFirst + 1;

        public void SetDraining(bool on)
        {
            Draining = on;
            _log($"드레인 {(on ? "켬 — 새 방 배정 중지, 진행 중인 방은 그대로" : "끔 — 배정 재개")}");
        }

        // ──────────────────────────────────────────────────────────────
        // 배정
        // ──────────────────────────────────────────────────────────────

        /// <param name="requester">인증된 요청자 Steam ID — 방장이 되고, 요청 제한 기준이 된다.</param>
        public async Task<AllocateResult> AllocateAsync(string gameVersion, string password, string requester)
        {
            if (Draining) return Fail(503, "draining", requester);

            List<Room> retire = null;
            lock (_lock)
            {
                // 요청 제한 — 인증된 Steam ID 기준(D11). PC방처럼 IP 를 공유해도 서로 막지 않는다.
                if (_opt.PerIpPerMinute > 0 && !TakeRequestToken("room:" + requester, _opt.PerIpPerMinute))
                    return Fail(429, "too_many_requests", requester);
                // 빈 방(전원 나감)은 세지 않는다 — 방에서 나와 바로 새 방을 만드는 건 정상 사용이다(11-25 실측: 빈 로비 60초 동안 이전 방이 막았다)
                if (_opt.PerIpRooms > 0 && CountRoomsOf(requester) >= _opt.PerIpRooms)
                    return Fail(429, "too_many_rooms", requester);
                // 같은 방장의 빈 방은 새 방을 만들면서 정리한다 — 빈 로비 시간이 끝나길 기다리며 포트를 잡고 있지 않게
                foreach (var r in _rooms.Values)
                    if (r.Requester == requester && r.Empty && r.KillReason == null) (retire ??= new List<Room>()).Add(r);
            }
            if (retire != null)
                foreach (var r in retire) Kill(r, "방장이 새 방을 만듦 — 이전 빈 방 정리");

            for (int attempt = 1; attempt <= MaxSpawnAttempts; attempt++)
            {
                Room room;
                lock (_lock)
                {
                    int port = PickFreePort();
                    if (port < 0) return Fail(503, "no_free_port", requester);
                    room = new Room { Id = NewId(), Port = port, Requester = requester, StartedUtc = DateTime.UtcNow, Secret = JoinToken.NewSecret() };
                    _rooms[room.Id] = room;
                    _byPort[port] = room;
                }

                if (!TrySpawn(room, gameVersion, password))
                {
                    Release(room);
                    return Fail(500, "spawn_failed", requester);
                }

                var done = await Task.WhenAny(room.Ready.Task, Task.Delay(ReadyTimeoutMs));
                if (done == room.Ready.Task && room.Ready.Task.Result)
                {
                    Allocated++;
                    if (_opt.ShowConsole) OpenViewer(room);
                    _log($"배정 room={room.Id} port={room.Port} pid={room.Proc.Id} 방장 steam={requester} 버전='{gameVersion}' 비밀방={(string.IsNullOrEmpty(password) ? "아니오" : "예")}");
                    SaveState();
                    return new AllocateResult(true, room.Id, room.Port, MakeToken(room, requester), 200, "");
                }

                // 기동 실패 — 대부분 포트를 이미 누가 쓰는 경우(종료 코드 1). 그 포트를 쉬게 하고 다음 포트로.
                bool exited = room.Proc.HasExited;
                _log($"기동 실패 room={room.Id} port={room.Port} 시도 {attempt}/{MaxSpawnAttempts} — " +
                     (exited ? $"종료 코드 {room.Proc.ExitCode} ('{room.LastLine}')" : $"{ReadyTimeoutMs}ms 안에 준비 안 됨"));
                lock (_lock) _portCooldownUntil[room.Port] = DateTime.UtcNow + PortCooldown;
                if (!exited) Kill(room, "기동 시간 초과", graceful: false);
                Release(room);
            }
            return Fail(503, "spawn_failed", requester);
        }

        /// <summary>
        /// 이미 있는 방에 참가할 입장 토큰 (D11). 방이 없거나 아직 준비 전이면 실패.
        /// 같은 사람이 여러 번 받아도 된다 — 서버가 같은 Steam ID 의 중복 입장을 막는다.
        /// </summary>
        public AllocateResult IssueJoinToken(string roomId, string steamId)
        {
            Room room;
            lock (_lock) _rooms.TryGetValue(roomId ?? "", out room);
            if (room == null || !room.Ready.Task.IsCompleted || !room.Ready.Task.Result || room.KillReason != null || room.Secret == null)
                return new AllocateResult(false, "", 0, "", 404, "room_not_found");
            _log($"입장 토큰 room={room.Id} steam={steamId}");
            return new AllocateResult(true, room.Id, room.Port, MakeToken(room, steamId), 200, "");
        }

        private string MakeToken(Room room, string steamId) =>
            JoinToken.Create(room.Secret, room.Id, steamId, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + _opt.TokenTtlSec);

        private bool TrySpawn(Room room, string gameVersion, string password)
        {
            try
            {
                // 방 로그는 서버가 직접 쓴다 — 관리자가 죽거나 재시작돼도 판 로그가 끊기지 않게.
                string logPath = Path.Combine(_opt.LogDir, "rooms", $"room_{DateTime.Now:yyyyMMdd_HHmmss}_{room.Id}_p{room.Port}.log");
                room.LogPath = logPath;

                var psi = new ProcessStartInfo(_opt.Dotnet)
                {
                    UseShellExecute = false,
                    RedirectStandardInput = true,     // 정상 종료 신호 "stop" 통로 (-stdinstop)
                    RedirectStandardOutput = true,    // 기동 확인 · 마지막 줄 확인용 (서버는 통로가 끊겨도 죽지 않는다)
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                    CreateNoWindow = true,
                };
                // ArgumentList — 비밀번호 · 이름에 공백 · 따옴표가 있어도 인자 하나로 안전하게 넘어간다.
                psi.ArgumentList.Add(_opt.ServerDll);
                psi.ArgumentList.Add("-port"); psi.ArgumentList.Add(room.Port.ToString());
                psi.ArgumentList.Add("-logfile"); psi.ArgumentList.Add(logPath);    // 방마다 파일 하나 (서버 기본 폴더의 50개 정리와 섞이지 않게)
                psi.ArgumentList.Add("-emptyexit"); psi.ArgumentList.Add(_opt.EmptyExitSec.ToString());
                psi.ArgumentList.Add("-nojoinexit"); psi.ArgumentList.Add(_opt.NoJoinSec.ToString());
                psi.ArgumentList.Add("-stdinstop");
                psi.ArgumentList.Add("-stdinsecret");                                   // 방 비밀값은 아래에서 표준 입력으로 (명령줄에 안 보이게)
                psi.ArgumentList.Add("-roomid"); psi.ArgumentList.Add(room.Id);
                psi.ArgumentList.Add("-mastersteam"); psi.ArgumentList.Add(room.Requester);
                if (!string.IsNullOrEmpty(gameVersion)) { psi.ArgumentList.Add("-gameversion"); psi.ArgumentList.Add(gameVersion); }
                // 비밀번호는 명령줄에 싣지 않는다 — 장비 안 다른 계정 · 작업 관리자에 보인다(11-25). 아래 표준 입력 둘째 줄로.
                bool hasPassword = !string.IsNullOrEmpty(password);
                if (hasPassword) psi.ArgumentList.Add("-stdinpassword");

                var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
                proc.OutputDataReceived += (_, e) => OnServerLine(room, e.Data, isError: false);
                proc.ErrorDataReceived += (_, e) => OnServerLine(room, e.Data, isError: true);
                proc.Exited += (_, _) => OnExited(room);
                room.Proc = proc;
                if (!proc.Start()) return false;
                try { room.ProcStartUtc = proc.StartTime.ToUniversalTime(); } catch { room.ProcStartUtc = DateTime.UtcNow; }
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();
                proc.StandardInput.WriteLine("secret " + JoinToken.SecretToText(room.Secret));
                if (hasPassword) proc.StandardInput.WriteLine("password " + Convert.ToBase64String(Encoding.UTF8.GetBytes(password)));
                proc.StandardInput.Flush();
                return true;
            }
            catch (Exception e)
            {
                _log($"서버 실행 실패 room={room.Id}: {e.Message} (server={_opt.ServerDll})");
                return false;
            }
        }

        private void OnServerLine(Room room, string line, bool isError)
        {
            if (line == null) return;
            // 서버 상태 줄 — 마지막 줄(종료 사유 표시용)로는 남기지 않는다
            if (line.EndsWith("@state empty", StringComparison.Ordinal)) { room.Empty = true; return; }
            if (line.EndsWith("@state occupied", StringComparison.Ordinal)) { room.Empty = false; return; }
            room.LastLine = line;
            // 서버가 소켓 수신까지 확인한 뒤에 찍는 줄 — 이걸 봐야 주소를 돌려준다(LiteNetLibTransport.StartServer).
            if (!isError && line.Contains("서버 시작 성공")) room.Ready.TrySetResult(true);
        }

        private void OnExited(Room room)
        {
            if (Interlocked.Exchange(ref room.ExitHandled, 1) == 1) return;
            int code;
            try { code = room.Proc.ExitCode; } catch { code = int.MinValue; }
            // 기동 확인 전에 끝났다 = 기동 실패. 배정 쪽(AllocateAsync)이 사유를 남기고 포트를 바꿔 다시 시도한다 — 이상 종료로 세지 않는다.
            if (room.Ready.TrySetResult(false)) return;
            if (!room.Ready.Task.Result) return;

            bool wasActive;
            lock (_lock) wasActive = _rooms.ContainsKey(room.Id);
            if (!wasActive) return;

            var age = DateTime.UtcNow - room.StartedUtc;
            if (room.KillReason != null)
                _log($"회수 room={room.Id} port={room.Port} — {room.KillReason} (수명 {age:hh\\:mm\\:ss})");
            else if (code == 0)
                _log($"종료 room={room.Id} port={room.Port} — 정상 ('{room.LastLine}', 수명 {age:hh\\:mm\\:ss})");
            else if (room.Adopted && code == int.MinValue)
                _log($"종료 room={room.Id} port={room.Port} — 재발견한 방이라 종료 코드를 모름(방 로그 확인, 수명 {age:hh\\:mm\\:ss})");
            else
            {
                AbnormalExits++;
                // 🔴 알림 대상 — 재시작하지 않는다(빈 방이 뜰 뿐). 운영 런북에서 이 줄을 알림에 건다.
                _log($"[이상 종료] room={room.Id} port={room.Port} 종료 코드 {code} — 재시작 안 함, 포트 회수 ('{room.LastLine}', 수명 {age:hh\\:mm\\:ss})");
            }
            Release(room);
        }

        // ──────────────────────────────────────────────────────────────
        // 회수 · 조회
        // ──────────────────────────────────────────────────────────────

        /// <summary>주기 점검 — 판 길이 상한을 넘은 서버를 끈다. (아무도 안 온 서버 · 빈 로비는 서버가 스스로 끝난다)</summary>
        public void Sweep()
        {
            List<Room> over = null, adopted = null;
            lock (_lock)
            {
                foreach (var r in _rooms.Values)
                {
                    if (r.Adopted) (adopted ??= new List<Room>()).Add(r);
                    if (_opt.MaxLifeSec > 0 && r.Ready.Task.IsCompleted && (DateTime.UtcNow - r.StartedUtc).TotalSeconds >= _opt.MaxLifeSec)
                        (over ??= new List<Room>()).Add(r);
                }
            }
            // 재발견 방 — 종료 이벤트가 안 올 수 있고(자식 프로세스가 아님 · Linux), 상태 줄은 방 로그에서 읽는다
            if (adopted != null)
                foreach (var r in adopted)
                {
                    bool exited;
                    try { exited = r.Proc.HasExited; } catch { exited = true; }
                    if (exited) { OnExited(r); continue; }
                    TailStateLines(r);
                }
            if (over == null) return;
            foreach (var r in over) Kill(r, $"판 길이 상한 {_opt.MaxLifeSec}초 초과");
        }

        public bool KillById(string id, string reason)
        {
            Room r;
            lock (_lock) _rooms.TryGetValue(id, out r);
            if (r == null) return false;
            Kill(r, reason);
            return true;
        }

        public List<object> Snapshot()
        {
            var list = new List<object>();
            lock (_lock)
            {
                foreach (var r in _rooms.Values)
                    list.Add(new
                    {
                        roomId = r.Id,
                        port = r.Port,
                        pid = SafePid(r),
                        ageSec = (int)(DateTime.UtcNow - r.StartedUtc).TotalSeconds,
                        requester = r.Requester,
                        ready = r.Ready.Task.IsCompleted && r.Ready.Task.Result,
                        empty = r.Empty,
                        adopted = r.Adopted,
                    });
            }
            return list;
        }

        // ──────────────────────────────────────────────────────────────

        /// <summary>
        /// 서버를 끈다. 기본은 정상 종료 — stdin 으로 "stop" 을 보내 서버가 접속자에게 알리고 끝나게 한 뒤,
        /// <see cref="GracefulStopMs"/> 안에 안 꺼지면 강제로 끈다. (그냥 죽이면 접속자는 끊김 판정 10초 뒤에야 안다)
        /// </summary>
        private void Kill(Room room, string reason, bool graceful = true)
        {
            if (room.KillReason != null) return;   // 이미 끄는 중
            room.KillReason = reason;
            try
            {
                if (room.Proc.HasExited) return;
                // 재발견 방은 표준 입력 통로가 없다 → 정상 종료 신호를 못 보낸다(접속자는 끊김 판정 10초 뒤에 안다)
                if (graceful && room.Adopted)
                {
                    _log($"재발견 방이라 정상 종료 신호 불가 — 강제 종료 room={room.Id}");
                    graceful = false;
                }
                if (graceful)
                {
                    room.Proc.StandardInput.WriteLine("stop");
                    room.Proc.StandardInput.Flush();
                    _ = Task.Delay(GracefulStopMs).ContinueWith(_ => HardKill(room));
                }
                else HardKill(room);
            }
            catch (Exception e)
            {
                _log($"정상 종료 신호 실패 room={room.Id}: {e.Message} — 강제 종료");
                HardKill(room);
            }
        }

        private void HardKill(Room room)
        {
            try { if (!room.Proc.HasExited) { room.Proc.Kill(entireProcessTree: true); _log($"강제 종료 room={room.Id} port={room.Port}"); } }
            catch (Exception e) { _log($"끄기 실패 room={room.Id}: {e.Message}"); }
        }

        private void Release(Room room)
        {
            bool removed;
            lock (_lock)
            {
                removed = _rooms.TryGetValue(room.Id, out var cur) && cur == room;
                if (removed) _rooms.Remove(room.Id);
                if (_byPort.TryGetValue(room.Port, out var p) && p == room) _byPort.Remove(room.Port);
            }
            CloseViewerLater(room);
            if (removed && room.Ready.Task.IsCompleted && room.Ready.Task.Result) SaveState();
        }

        // ──────────────────────────────────────────────────────────────
        // 상태 파일 · 재발견 (11-25)
        // ──────────────────────────────────────────────────────────────

        /// <summary>살아 있는(기동 확인된) 방을 상태 파일에 쓴다. 임시 파일에 쓰고 바꿔 끼워 중간에 죽어도 파일이 깨지지 않게.</summary>
        private void SaveState()
        {
            var list = new List<SavedRoom>();
            lock (_lock)
            {
                foreach (var r in _rooms.Values)
                {
                    if (!r.Ready.Task.IsCompleted || !r.Ready.Task.Result || r.KillReason != null) continue;
                    list.Add(new SavedRoom
                    {
                        Id = r.Id, Port = r.Port, Pid = SafePid(r), Requester = r.Requester,
                        StartedUtc = r.StartedUtc, ProcStartUtc = r.ProcStartUtc,
                        Secret = JoinToken.SecretToText(r.Secret), LogPath = r.LogPath, Empty = r.Empty,
                    });
                }
            }
            lock (_stateLock)
            {
                try
                {
                    string tmp = StatePath + ".tmp";
                    File.WriteAllText(tmp, JsonSerializer.Serialize(list), new UTF8Encoding(false));
                    File.Move(tmp, StatePath, overwrite: true);
                }
                catch (Exception e) { _log($"상태 파일 쓰기 실패 — {e.Message} (재시작 시 기존 서버를 못 찾는다)"); }
            }
        }

        /// <summary>
        /// 관리자 기동 때 한 번 — 상태 파일의 방 중 아직 도는 서버를 다시 붙인다.
        /// 같은 pid 라도 시작 시각이 다르면(pid 재사용) 남의 프로세스라 붙이지 않는다. 포트 범위 밖 방도 붙이지 않는다.
        /// </summary>
        public void Recover()
        {
            List<SavedRoom> saved;
            try
            {
                if (!File.Exists(StatePath)) return;
                saved = JsonSerializer.Deserialize<List<SavedRoom>>(File.ReadAllText(StatePath)) ?? new List<SavedRoom>();
            }
            catch (Exception e) { _log($"상태 파일 읽기 실패 — {e.Message} (재발견 없이 시작)"); return; }

            int adopted = 0;
            foreach (var s in saved)
            {
                if (s == null || string.IsNullOrEmpty(s.Id)) continue;
                if (s.Port < _opt.PortFirst || s.Port > _opt.PortLast) { _log($"재발견 건너뜀 room={s.Id} port={s.Port} — 지금 포트 범위 밖"); continue; }

                Process p;
                try
                {
                    p = Process.GetProcessById(s.Pid);
                    if (p.HasExited) { _log($"재발견 없음 room={s.Id} port={s.Port} — 관리자가 꺼진 동안 끝남"); continue; }
                    if ((p.StartTime.ToUniversalTime() - s.ProcStartUtc).Duration() > ProcStartTolerance)
                    {
                        _log($"재발견 건너뜀 room={s.Id} pid={s.Pid} — 같은 번호의 다른 프로세스(시작 시각 다름)");
                        continue;
                    }
                }
                catch (Exception) { _log($"재발견 없음 room={s.Id} port={s.Port} — 관리자가 꺼진 동안 끝남"); continue; }

                byte[] secret;
                try { secret = JoinToken.SecretFromText(s.Secret); } catch { secret = null; }
                var room = new Room
                {
                    Id = s.Id, Port = s.Port, Requester = s.Requester, StartedUtc = s.StartedUtc, ProcStartUtc = s.ProcStartUtc,
                    Secret = secret, Proc = p, LogPath = s.LogPath, Empty = s.Empty, Adopted = true,
                };
                room.Ready.TrySetResult(true);
                lock (_lock)
                {
                    if (_byPort.ContainsKey(room.Port)) continue;
                    _rooms[room.Id] = room;
                    _byPort[room.Port] = room;
                }
                try { p.EnableRaisingEvents = true; p.Exited += (_, _) => OnExited(room); } catch { /* 주기 점검이 HasExited 로 잡는다 */ }
                TailStateLines(room);   // 관리자가 꺼진 동안의 '@state' 줄까지 읽어 빈 방 여부를 맞춘다
                if (_opt.ShowConsole) OpenViewer(room);
                adopted++;
                _log($"재발견 room={room.Id} port={room.Port} pid={s.Pid} 방장 steam={room.Requester} 빈 방={(room.Empty ? "예" : "아니오")} " +
                     $"(수명 {DateTime.UtcNow - room.StartedUtc:hh\\:mm\\:ss}) — 회수는 강제 종료로만" +
                     (secret == null ? " · ⚠️ 방 비밀값 없음: 새 참가 토큰 발급 불가" : ""));
            }
            if (saved.Count > 0) _log($"재발견 {adopted}/{saved.Count}개");
            SaveState();
        }

        /// <summary>재발견 방: 서버가 방 로그에 쓴 '@state empty|occupied' 줄을 지난번 읽은 곳부터 따라 읽는다.</summary>
        private void TailStateLines(Room room)
        {
            if (string.IsNullOrEmpty(room.LogPath)) return;
            try
            {
                using var fs = new FileStream(room.LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (fs.Length <= room.LogOffset) return;
                fs.Seek(room.LogOffset, SeekOrigin.Begin);
                var buf = new byte[fs.Length - room.LogOffset];
                int n = fs.Read(buf, 0, buf.Length);
                int lastNl = Array.LastIndexOf(buf, (byte)'\n', n - 1);
                if (lastNl < 0) return;   // 아직 줄이 다 안 써졌다
                room.LogOffset += lastNl + 1;
                bool before = room.Empty;
                foreach (var line in Encoding.UTF8.GetString(buf, 0, lastNl + 1).Split('\n'))
                {
                    string t = line.TrimEnd('\r');
                    if (t.EndsWith("@state empty", StringComparison.Ordinal)) room.Empty = true;
                    else if (t.EndsWith("@state occupied", StringComparison.Ordinal)) room.Empty = false;
                }
                if (before != room.Empty) SaveState();
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        // ── -showconsole: 방 로그 보기 창 (로컬 시험 전용) ─────────────────
        //   서버 자체 콘솔은 띄울 수 없다 — 관리자가 서버의 표준 입출력(기동 확인 · 상태 줄 · 종료 신호)을 쓰고 있어서.
        //   대신 서버가 직접 쓰는 방 로그 파일을 실시간으로 따라가는 창을 띄운다.

        private void OpenViewer(Room room)
        {
            if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(room.LogPath)) return;
            try
            {
                string title = $"LockstepKit room {room.Id} :{room.Port}";
                string cmd = $"$Host.UI.RawUI.WindowTitle='{title}'; [Console]::OutputEncoding=[Text.Encoding]::UTF8; " +
                             $"Get-Content -LiteralPath '{room.LogPath.Replace("'", "''")}' -Wait -Encoding UTF8";
                room.Viewer = Process.Start(new ProcessStartInfo("powershell.exe",
                    "-NoProfile -NoExit -Command \"" + cmd.Replace("\"", "\\\"") + "\"") { UseShellExecute = true });
            }
            catch (Exception e) { _log($"방 로그 창 열기 실패 room={room.Id}: {e.Message}"); }
        }

        /// <summary>방이 끝나면 마지막 줄을 볼 수 있게 10초 뒤 창을 닫는다.</summary>
        private static void CloseViewerLater(Room room)
        {
            var v = room.Viewer;
            room.Viewer = null;
            if (v == null) return;
            _ = Task.Delay(10_000).ContinueWith(_ => { try { if (!v.HasExited) v.Kill(); } catch { } v.Dispose(); });
        }

        /// <summary>범위 안에서 쓰지 않는 · 쉬는 중이 아닌 포트를 돌아가며 고른다(방금 반납한 포트를 바로 다시 쓰지 않게). 없으면 -1.</summary>
        private int PickFreePort()
        {
            int n = Capacity;
            var now = DateTime.UtcNow;
            for (int i = 0; i < n; i++)
            {
                int port = _nextPortCursor;
                _nextPortCursor = port >= _opt.PortLast ? _opt.PortFirst : port + 1;
                if (_byPort.ContainsKey(port)) continue;
                if (_portCooldownUntil.TryGetValue(port, out var until))
                {
                    if (now < until) continue;
                    _portCooldownUntil.Remove(port);
                }
                return port;
            }
            return -1;
        }

        private int CountRoomsOf(string requester)
        {
            int n = 0;
            foreach (var r in _rooms.Values) if (r.Requester == requester && !r.Empty && r.KillReason == null) n++;
            return n;
        }

        /// <summary>인증 전 단계 제한 — IP 당 분당 60회. 쓰레기 티켓으로 Steam 호출을 쏟는 것을 막는다.</summary>
        public bool TakeAuthToken(string ip)
        {
            lock (_lock) return TakeRequestToken("ip:" + ip, 60);
        }

        /// <summary>참가 토큰 요청 제한 — 계정당 분당 30회.</summary>
        public bool TakeJoinToken(string steamId)
        {
            lock (_lock) return TakeRequestToken("join:" + steamId, 30);
        }

        private bool TakeRequestToken(string key, int perMinute)
        {
            var now = DateTime.UtcNow;
            if (!_requestTimes.TryGetValue(key, out var q)) _requestTimes[key] = q = new Queue<DateTime>();
            while (q.Count > 0 && (now - q.Peek()).TotalSeconds >= 60) q.Dequeue();
            if (q.Count >= perMinute) return false;
            q.Enqueue(now);
            return true;
        }

        private AllocateResult Fail(int status, string error, string requester)
        {
            _log($"배정 거절 요청={requester} — {error}");
            return new AllocateResult(false, "", 0, "", status, error);
        }

        private static int SafePid(Room r)
        {
            try { return r.Proc?.Id ?? 0; } catch { return 0; }
        }

        private static string NewId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
    }
}
