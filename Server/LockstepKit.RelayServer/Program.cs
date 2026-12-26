using System.Diagnostics;
using System.Net;
using System.Text;
using LockstepKit.Core;
using LockstepKit.Protocol;
using LockstepKit.Protocol.Messages;
using LockstepKit.Protocol.Server;
using LockstepKit.Protocol.Transport;

namespace LockstepKit.RelayServer
{
    /// <summary>
    /// 단일 프로세스 · 단일 UDP 포트 멀티룸 중계서버.
    /// <para>
    /// - UDP 소켓 1개(<see cref="LiteNetLibTransport"/>) 위에서 <see cref="MultiRoomRouter"/>가 수백 개의 <see cref="ServerRoom"/>을 동시에 중계합니다.<br/>
    /// - HTTP 제어 API는 기존 <c>RoomAllocator</c>와 호환되는 <c>/v1/rooms</c>, <c>/v1/rooms/{id}/join</c> 및
    ///   공개 방 목록 <c>/v1/rooms/public</c>을 제공합니다.
    /// </para>
    /// </summary>
    internal static class Program
    {
        private const int PollIntervalMs = 1;
        private const int StatusIntervalMs = 30_000;
        private const int KeepLogFiles = 50;

        private static readonly object LogLock = new object();
        private static StreamWriter _logFile;

        private static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;

            RelayServerOptions opt;
            try { opt = RelayServerOptions.Parse(args); }
            catch (ArgumentException e)
            {
                Console.Error.WriteLine(e.Message);
                return 2;
            }

            BindProtocol();
            OpenLogFile(opt.LogFile, opt.UdpPort);
            KitLog.Info(LogCategory.Transport, $"[RelayServer] 시작 — {opt.Describe()} protocol={NetworkConst.ProtocolVersion}");

            var transport = new LiteNetLibTransport(new TransportConfig
            {
                MaxConnections = opt.MaxPeers,
            })
            {
                EnableTrafficStats = true,
            };

            if (!transport.StartServer(opt.UdpPort))
            {
                KitLog.Error(LogCategory.Transport, $"[RelayServer] UDP 포트 {opt.UdpPort} 열기 실패 — 종료");
                CloseLogFile();
                return 1;
            }

            using var router = new MultiRoomRouter(transport, new MultiRoomRouterConfig
            {
                MaxRooms = opt.MaxRooms,
                TokenTtlSec = opt.TokenTtlSec,
                EmptyLobbyExitSec = opt.EmptyExitSec,
                NoJoinExitSec = opt.NoJoinExitSec,
                MaxRoomLifetimeSec = opt.MaxLifetimeSec,
                AllowClientSeed = opt.DevSeed,
            });

            // 1) 전용 릴레이 루프 스레드 (1ms 주기 Poll + 방 Update)
            var stopSignal = new ManualResetEventSlim(false);
            var relayThread = new Thread(() => RunRelayLoop(router, transport, stopSignal))
            {
                IsBackground = false,
                Name = "relay-udp-loop",
                Priority = ThreadPriority.AboveNormal,
            };
            relayThread.Start();

            // 2) HTTP 제어 API (방 생성 · 참가 토큰 발급 · 공개 방 목록 · 드레인)
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = Array.Empty<string>() });
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls(opt.HttpListen);
            var app = builder.Build();

            bool devAuth = opt.Auth == "dev";

            (string accountId, IResult error) Authenticate(HttpContext ctx, string ticket)
            {
                if (devAuth && !IsLocalOrPrivate(ctx.Connection.RemoteIpAddress))
                    return (null, Results.Json(new { error = "dev_auth_local_only" }, statusCode: 403));

                if (string.IsNullOrWhiteSpace(ticket) || ticket.Length > 128)
                    return (null, Results.Json(new { error = "auth_failed" }, statusCode: 401));

                string trimmed = ticket.Trim();
                if (devAuth)
                {
                    if (!trimmed.StartsWith("dev:", StringComparison.Ordinal) || trimmed.Length <= 4)
                        return (null, Results.Json(new { error = "auth_failed" }, statusCode: 401));
                    string id = trimmed.Substring(4).Trim();
                    if (string.IsNullOrEmpty(id) || id.IndexOf('|') >= 0)
                        return (null, Results.Json(new { error = "auth_failed" }, statusCode: 401));
                    return (id, null);
                }

                if (trimmed.IndexOf('|') >= 0)
                    return (null, Results.Json(new { error = "auth_failed" }, statusCode: 401));
                return (trimmed, null);
            }

            app.MapGet("/health", () => Results.Json(new
            {
                ok = true,
                rooms = router.RoomCount,
                capacity = router.MaxRooms,
                peers = router.ConnectedPeersCount,
                maxPeers = opt.MaxPeers,
                draining = router.Draining,
                udpPort = opt.UdpPort,
            }));

            app.MapPost("/v1/rooms", async (HttpContext ctx) =>
            {
                CreateRelayRoomRequest req;
                try { req = await ctx.Request.ReadFromJsonAsync<CreateRelayRoomRequest>(); }
                catch { return Results.Json(new { error = "bad_request" }, statusCode: 400); }
                req ??= new CreateRelayRoomRequest();

                if (TooLong(req.GameVersion, 64) || TooLong(req.Password, 64) || TooLong(req.RoomName, 48))
                    return Results.Json(new { error = "bad_request" }, statusCode: 400);

                var (accountId, error) = Authenticate(ctx, req.Ticket);
                if (error != null) return error;

                bool isPublic = req.IsPublic ?? true;
                var r = router.CreateRoom(accountId, req.GameVersion ?? "", req.Password ?? "", req.RoomName ?? "", isPublic);
                return r.Ok
                    ? Results.Json(new { roomId = r.RoomId, host = opt.PublicHost, port = opt.UdpPort, token = r.Token })
                    : Results.Json(new { error = r.Error }, statusCode: r.StatusCode);
            });

            app.MapPost("/v1/rooms/{id}/join", async (HttpContext ctx, string id) =>
            {
                JoinRelayRoomRequest req;
                try { req = await ctx.Request.ReadFromJsonAsync<JoinRelayRoomRequest>(); }
                catch { return Results.Json(new { error = "bad_request" }, statusCode: 400); }
                req ??= new JoinRelayRoomRequest();

                var (accountId, error) = Authenticate(ctx, req.Ticket);
                if (error != null) return error;

                var r = router.IssueJoinToken(id, accountId);
                return r.Ok
                    ? Results.Json(new { roomId = r.RoomId, host = opt.PublicHost, port = opt.UdpPort, token = r.Token })
                    : Results.Json(new { error = r.Error }, statusCode: r.StatusCode);
            });

            app.MapGet("/v1/rooms/public", (HttpContext ctx) =>
            {
                bool includeInGame = ctx.Request.Query["inGame"] == "1";
                var rooms = router.ListPublicRooms(includeInGame);
                return Results.Json(new { rooms });
            });

            app.MapGet("/v1/rooms", (HttpContext ctx) =>
                IsLocal(ctx) ? Results.Json(new { rooms = router.ListAllRooms() }) : Results.StatusCode(403));

            app.MapDelete("/v1/rooms/{id}", (HttpContext ctx, string id) =>
                !IsLocal(ctx) ? Results.StatusCode(403)
                : router.CloseRoom(id, "운영자 요청") ? Results.Json(new { ok = true }) : Results.Json(new { error = "not_found" }, statusCode: 404));

            app.MapPost("/v1/drain", (HttpContext ctx, int on) =>
            {
                if (!IsLocal(ctx)) return Results.StatusCode(403);
                router.SetDraining(on != 0);
                return Results.Json(new { draining = router.Draining });
            });

            int exitCode = 0;
            try
            {
                app.Run();
            }
            catch (Exception ex)
            {
                KitLog.Error(LogCategory.Transport, $"[RelayServer] HTTP 시작 실패 — {ex.Message}");
                exitCode = 1;
            }
            finally
            {
                KitLog.Info(LogCategory.Transport, "[RelayServer] 종료 중...");
                stopSignal.Set();
                relayThread.Join(TimeSpan.FromSeconds(5));
                transport.Stop(disconnectPeers: true);
                CloseLogFile();
            }

            return exitCode;
        }

        private static void RunRelayLoop(MultiRoomRouter router, LiteNetLibTransport transport, ManualResetEventSlim stop)
        {
            var statusWatch = Stopwatch.StartNew();
            while (!stop.IsSet)
            {
                try
                {
                    router.PollAndUpdate();
                }
                catch (Exception ex)
                {
                    KitLog.Error(LogCategory.Transport, $"[RelayServer] 릴레이 루프 예외: {ex.Message}");
                }

                if (statusWatch.ElapsedMilliseconds >= StatusIntervalMs)
                {
                    statusWatch.Restart();
                    string traffic = transport.TryGetTraffic(out long bytesIn, out long bytesOut, out _, out _, out _)
                        ? $"tx={bytesOut / 1024}KB rx={bytesIn / 1024}KB"
                        : "";
                    KitLog.Info(LogCategory.Transport,
                        $"[RelayServer] 방 {router.RoomCount}/{router.MaxRooms} · 접속 {router.ConnectedPeersCount} · 누적 {router.TotalCreated}" +
                        (router.Draining ? " · 드레인 중" : "") + (string.IsNullOrEmpty(traffic) ? "" : $" · {traffic}"));
                }

                stop.Wait(PollIntervalMs);
            }
        }

        private static bool IsLocal(HttpContext ctx) =>
            ctx.Connection.RemoteIpAddress is { } ip && IPAddress.IsLoopback(ip);

        private static bool IsLocalOrPrivate(IPAddress ip)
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

        private static void BindProtocol()
        {
            KitLog.Sink = (channel, level, message) =>
            {
                var w = level == LockstepKit.Core.LogLevel.Info ? Console.Out : Console.Error;
                string tag = level == LockstepKit.Core.LogLevel.Info ? "" : $"[{level}] ";
                string line = $"{DateTime.Now:HH:mm:ss.fff} {tag}{message}";
                try { w.WriteLine(line); } catch (IOException) { }
                lock (LogLock) { _logFile?.WriteLine(line); }
            };
            WordFilter.BaseDirectory = Path.Combine(AppContext.BaseDirectory, "StreamingAssets");
            BuildVersion.AppVersion = typeof(Program).Assembly.GetName().Version?.ToString() ?? "";
        }

        private static void OpenLogFile(string path, int port)
        {
            if (string.Equals(path, "none", StringComparison.OrdinalIgnoreCase)) return;
            try
            {
                if (string.IsNullOrEmpty(path))
                {
                    string dir = Path.Combine(AppContext.BaseDirectory, "Logs");
                    Directory.CreateDirectory(dir);
                    PruneLogs(dir);
                    path = Path.Combine(dir, $"relay_{DateTime.Now:yyyyMMdd_HHmmss}_p{port}.log");
                }
                else
                {
                    string dir = Path.GetDirectoryName(Path.GetFullPath(path));
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                }
                var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
                _logFile = new StreamWriter(fs, new UTF8Encoding(false)) { AutoFlush = true };
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"[RelayServer] 로그 파일 열기 실패: {e.Message}");
            }
        }

        private static void PruneLogs(string dir)
        {
            var files = new DirectoryInfo(dir).GetFiles("relay_*.log");
            if (files.Length < KeepLogFiles) return;
            Array.Sort(files, (a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
            for (int i = KeepLogFiles - 1; i < files.Length; i++)
            {
                try { files[i].Delete(); } catch { }
            }
        }

        private static void CloseLogFile()
        {
            lock (LogLock) { _logFile?.Dispose(); _logFile = null; }
        }
    }

    public sealed class CreateRelayRoomRequest
    {
        public string Ticket { get; set; }
        public string GameVersion { get; set; }
        public string Password { get; set; }
        public string RoomName { get; set; }
        public bool? IsPublic { get; set; }
    }

    public sealed class JoinRelayRoomRequest
    {
        public string Ticket { get; set; }
    }
}
