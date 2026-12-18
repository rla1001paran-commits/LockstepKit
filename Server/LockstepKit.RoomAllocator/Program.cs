using System.Net;
using System.Text;

namespace LockstepKit.RoomAllocator
{
    /// <summary>
    /// [H3-DSd 3-2] 방 배정 관리자 진입점 — 상시 실행 1개 (D10, 2026-11-25).
    ///
    /// <code>
    /// 장비 안에서 일어나는 일
    ///   관리자      항상 떠 있음 (이 프로그램)
    ///   방 요청     → 빈 포트에 데디 서버 프로세스 1개 기동 → 주소 반환     (방 = 로비부터 판 끝까지)
    ///   서버 종료   판 끝 · 빈 로비 · 아무도 안 옴 = 서버가 스스로 / 판 길이 상한 = 관리자가 끔 / 충돌 = 다시 안 띄움
    ///   관리자 종료 이미 뜬 서버는 계속 돈다 (판 영향 없음)
    /// </code>
    ///
    /// HTTP  (티켓 = 클라가 SteamUser.GetAuthTicketForWebApi("lockstep-room") 로 받은 값의 16진 문자열 — D11)
    ///   POST   /v1/rooms             {"ticket","gameVersion","password"} → 200 {"roomId","host","port","token"} · 401 인증 실패 · 429 요청 제한 · 503 포트 없음/드레인
    ///   POST   /v1/rooms/{id}/join   {"ticket"} → 200 {"roomId","host","port","token"} · 401 · 404 방 없음 · 429
    ///          token = 그 방 전용 입장 토큰(기본 2분) → 클라가 게임 서버 참가 요청(JoinToken)에 싣는다. 방을 만든 사람이 방장
    ///   GET    /health          → {"ok","rooms","capacity","draining"}
    ///   GET    /v1/rooms        (이 장비에서만) 살아 있는 방 목록
    ///   DELETE /v1/rooms/{id}   (이 장비에서만) 방 강제 종료
    ///   POST   /v1/drain?on=1   (이 장비에서만) 새 배정 중지 / on=0 재개
    ///
    /// 재시작: 살아 있는 방을 상태 파일(<c>Logs/rooms_state_&lt;HTTP 포트&gt;.json</c>)에 적어 두고, 다시 켜지면 아직 도는 서버를 다시 붙인다(<see cref="RoomTable.Recover"/>, 11-25).
    /// -auth dev 는 사내망 요청만 받는다(11-25).
    /// ⚠️ 시제품 — 아직 없음: HTTPS(솔루션팀 앞단) · 관리자 이중화. 실제 Steam 확인은 키 발급 후 첫 시험 필요(-auth dev 로만 시험됨).
    /// </summary>
    internal static class Program
    {
        private static readonly object LogLock = new object();
        private static StreamWriter _logFile;

        private static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;

            AllocatorOptions opt;
            try { opt = AllocatorOptions.Parse(args); }
            catch (ArgumentException e) { Console.Error.WriteLine(e.Message); return 2; }

            Directory.CreateDirectory(opt.LogDir);
            _logFile = new StreamWriter(new FileStream(Path.Combine(opt.LogDir, $"allocator_{DateTime.Now:yyyyMMdd_HHmmss}.log"),
                FileMode.Append, FileAccess.Write, FileShare.Read), new UTF8Encoding(false)) { AutoFlush = true };

            Log($"[Allocator] 시작 — {opt.Describe()}");
            if (!File.Exists(opt.ServerDll))
            {
                Log($"[Allocator] 데디 서버 dll 이 없다 — {opt.ServerDll} (Server/LockstepKit.DedicatedServer 에서 dotnet build -c Release)");
                return 2;
            }

            ITicketVerifier verifier;
            try { verifier = opt.CreateVerifier(); }
            catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException)
            {
                Log($"[Allocator] 인증 설정 오류 — {e.Message}");
                return 2;
            }
            Log($"[Allocator] 티켓 확인 = {verifier.Describe}");
            bool devAuth = opt.Auth == "dev";
            if (devAuth) Log("[Allocator] 개발용 인증 — 이 장비 · 사내망(사설 IP) 요청만 받는다. 인터넷 주소의 요청은 403");

            var rooms = new RoomTable(opt, m => Log("[Allocator] " + m));
            rooms.Recover();

            // 공통 — 인증 전 IP 제한 → 티켓 확인 → Steam ID. 실패면 오류 응답.
            async Task<(string steamId, IResult error)> Authenticate(HttpContext ctx, string ticket)
            {
                string ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "";
                // 개발용 인증은 'dev:<아무 Steam ID>' 를 믿는다 → 인터넷에 열리면 누구나 아무 계정으로 방을 만든다.
                //   실수로 -auth dev 인 채 공인 주소에 띄워도 막히게 사내망 요청만 받는다(11-25, 보안 요구서 §4.1).
                if (devAuth && !IsLocalOrPrivate(ctx.Connection.RemoteIpAddress))
                {
                    Log($"[Allocator] 개발용 인증 거절 — 사내망 밖 요청 ip={ip}");
                    return (null, Results.Json(new { error = "dev_auth_local_only" }, statusCode: 403));
                }
                if (!rooms.TakeAuthToken(ip)) return (null, Results.Json(new { error = "too_many_requests" }, statusCode: 429));
                var t = await verifier.VerifyAsync(ticket);
                if (!t.Ok)
                {
                    Log($"[Allocator] 인증 실패 ip={ip} — {t.Error}");
                    return (null, Results.Json(new { error = "auth_failed" }, statusCode: 401));
                }
                return (t.SteamId, null);
            }

            // 인자를 웹 설정으로 넘기지 않는다 — '-port' 같은 우리 인자를 ASP.NET 이 설정으로 오해하지 않게.
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = Array.Empty<string>() });
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls(opt.Listen);
            var app = builder.Build();

            app.MapGet("/health", () => Results.Json(new { ok = true, rooms = rooms.Count, capacity = rooms.Capacity, draining = rooms.Draining }));

            app.MapPost("/v1/rooms", async (HttpContext ctx) =>
            {
                CreateRoomRequest req;
                try { req = await ctx.Request.ReadFromJsonAsync<CreateRoomRequest>(); }
                catch { return Results.Json(new { error = "bad_request" }, statusCode: 400); }
                req ??= new CreateRoomRequest();
                if (TooLong(req.GameVersion, 64) || TooLong(req.Password, 64))
                    return Results.Json(new { error = "bad_request" }, statusCode: 400);

                var (steamId, error) = await Authenticate(ctx, req.Ticket);
                if (error != null) return error;
                var r = await rooms.AllocateAsync(req.GameVersion ?? "", req.Password ?? "", steamId);
                return r.Ok
                    ? Results.Json(new { roomId = r.RoomId, host = opt.PublicHost, port = r.Port, token = r.Token })
                    : Results.Json(new { error = r.Error }, statusCode: r.Status);
            });

            app.MapPost("/v1/rooms/{id}/join", async (HttpContext ctx, string id) =>
            {
                JoinRoomRequest req;
                try { req = await ctx.Request.ReadFromJsonAsync<JoinRoomRequest>(); }
                catch { return Results.Json(new { error = "bad_request" }, statusCode: 400); }
                req ??= new JoinRoomRequest();

                var (steamId, error) = await Authenticate(ctx, req.Ticket);
                if (error != null) return error;
                if (!rooms.TakeJoinToken(steamId)) return Results.Json(new { error = "too_many_requests" }, statusCode: 429);
                var r = rooms.IssueJoinToken(id, steamId);
                return r.Ok
                    ? Results.Json(new { roomId = r.RoomId, host = opt.PublicHost, port = r.Port, token = r.Token })
                    : Results.Json(new { error = r.Error }, statusCode: r.Status);
            });

            app.MapGet("/v1/rooms", (HttpContext ctx) => IsLocal(ctx) ? Results.Json(rooms.Snapshot()) : Results.StatusCode(403));

            app.MapDelete("/v1/rooms/{id}", (HttpContext ctx, string id) =>
                !IsLocal(ctx) ? Results.StatusCode(403)
                : rooms.KillById(id, "운영자 요청") ? Results.Json(new { ok = true }) : Results.Json(new { error = "not_found" }, statusCode: 404));

            app.MapPost("/v1/drain", (HttpContext ctx, int on) =>
            {
                if (!IsLocal(ctx)) return Results.StatusCode(403);
                rooms.SetDraining(on != 0);
                return Results.Json(new { draining = rooms.Draining });
            });

            // 주기 점검 — 판 길이 상한 · 상태 한 줄
            using var timer = new Timer(_ => rooms.Sweep(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
            using var status = new Timer(_ => Log($"[Allocator] 방 {rooms.Count}/{rooms.Capacity} · 누적 배정 {rooms.Allocated} · 이상 종료 {rooms.AbnormalExits}{(rooms.Draining ? " · 드레인 중" : "")}"),
                null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));

            try { app.Run(); }
            catch (Exception e) { Log($"[Allocator] HTTP 시작 실패 — {e.Message}"); return 1; }

            Log("[Allocator] 종료 — 이미 뜬 서버는 그대로 둔다(진행 중인 판 보호)");
            lock (LogLock) { _logFile?.Dispose(); _logFile = null; }
            return 0;
        }

        private static bool IsLocal(HttpContext ctx) => ctx.Connection.RemoteIpAddress is { } ip && IPAddress.IsLoopback(ip);

        /// <summary>이 장비(루프백) 또는 사설망 주소인가 — IPv4 10/8 · 172.16/12 · 192.168/16 · 169.254/16, IPv6 fc00::/7 · fe80::/10.</summary>
        internal static bool IsLocalOrPrivate(IPAddress ip)
        {
            if (ip == null) return false;
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            if (IPAddress.IsLoopback(ip)) return true;
            byte[] b = ip.GetAddressBytes();
            if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254);
            if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
                return (b[0] & 0xFE) == 0xFC || ip.IsIPv6LinkLocal;
            return false;
        }

        private static bool TooLong(string s, int max) => s != null && s.Length > max;

        private static void Log(string message)
        {
            string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}";
            lock (LogLock)
            {
                Console.WriteLine(line);
                _logFile?.WriteLine(line);
            }
        }
    }

    /// <summary>방 만들기 요청 — 방장 클라가 보낸다. 방장 = 티켓으로 확인된 Steam ID (D11).</summary>
    public sealed class CreateRoomRequest
    {
        public string Ticket { get; set; }
        public string GameVersion { get; set; }
        public string Password { get; set; }
    }

    /// <summary>이미 있는 방에 참가할 입장 토큰 요청.</summary>
    public sealed class JoinRoomRequest
    {
        public string Ticket { get; set; }
    }
}
