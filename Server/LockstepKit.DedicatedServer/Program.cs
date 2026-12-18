using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using LockstepKit.Core;
using LockstepKit.Protocol;
using LockstepKit.Protocol.Messages;
using LockstepKit.Protocol.Server;
using LockstepKit.Protocol.Transport;

namespace LockstepKit.DedicatedServer
{
    /// <summary>
    /// [H3-DSc 2-1] 데디 중계 서버 진입점 — 1 프로세스 = 1 방.
    ///
    /// 인자:  -port &lt;번호&gt; (기본 7777) · -password &lt;문자열&gt; (비면 공개 방)
    ///        -gameversion &lt;값&gt; (방장의 빌드 버전 "steam:&lt;id&gt;"/"dev". 비면 첫 입장자 값이 방 기준 — ServerRoomConfig.GameVersion)
    ///        -devseed (개발: 방장이 보낸 시드를 그대로 쓴다 — 야간 자동 테스트 재현용)
    ///        -mastername &lt;이름&gt; (이 이름으로 들어온 사람을 방장으로. 비면 첫 입장자 — M2 에서 스팀 ID 로 바뀐다)
    ///        -emptyexit &lt;초&gt; (로비에 있던 사람이 전원 나가 이만큼 비어 있으면 종료. 기본 60, 0 = 끄기 — L2)
    ///        -logfile &lt;경로&gt; (콘솔 출력을 파일에도. 기본 = 실행 폴더 Logs\server_&lt;시각&gt;_p&lt;포트&gt;.log, 최근 50개 유지. "none" = 끄기 — L2)
    ///        -nojoinexit &lt;초&gt; (기동 후 이만큼 아무도 입장하지 않으면 종료. 기본 0 = 끄기 — 방 배정 관리자가 넣는다, H3-DSd 11-25)
    ///        -stdinstop (표준 입력으로 "stop" 한 줄을 받으면 접속자에게 알리고 정상 종료 — 방 배정 관리자가 강제 회수할 때. 입력이 끊겨도 종료하지 않는다)
    ///        -stdinsecret (기동 직후 표준 입력 첫 줄 "secret &lt;base64&gt;" = 방 비밀값 → 입장 토큰을 요구한다. 못 받으면 종료 코드 3 — H3-DSb · D11)
    ///        -stdinpassword (-stdinsecret 다음 줄 "password &lt;base64 UTF-8&gt;" = 비밀방 비밀번호. 명령줄 -password 는 장비 안 다른 계정에 보이므로 관리자는 이쪽을 쓴다 — 11-25.
    ///                        -password 는 관리자 없이 띄우는 서버(야간 · 로컬 시험)용으로 남는다)
    ///        -roomid &lt;ID&gt; (입장 토큰의 방 ID 와 대조) · -mastersteam &lt;Steam ID&gt; (토큰 방의 방장 — 관리자가 확인한 방 만든 사람)
    /// 판이 시작된 뒤 전원이 나가면 스스로 끝난다 (1 프로세스 = 1 판).
    /// 종료:  Ctrl+C
    /// </summary>
    internal static class Program
    {
        private const int PollIntervalMs = 1;          // 전송 계층 Poll 간격. 락스텝 20틱/초(50ms) 대비 충분히 촘촘하게
        private const int StatusIntervalMs = 10_000;   // 상태 한 줄 출력 간격
        private const int DefaultEmptyExitSec = 60;    // 빈 로비 종료 유예 — 방장이 잠깐 나갔다 다시 들어오는 정도는 기다린다
        private const int KeepLogFiles = 50;           // 기본 로그 폴더에 남길 파일 수

        private static readonly object LogLock = new object();
        private static StreamWriter _logFile;
        private static volatile bool _consoleBroken;

        private static int Main(string[] args)
        {
            // 한글 로그 — 기본 콘솔 코드 페이지(cp949)로 내보내면 리디렉션한 파일·원격 콘솔에서 깨진다
            Console.OutputEncoding = System.Text.Encoding.UTF8;

            int port = NetworkConst.DefaultPort;
            string password = "";
            string gameVersion = "";
            bool devSeed = false;
            string masterName = "";
            int emptyExitSec = DefaultEmptyExitSec;
            string logFile = "";
            int noJoinExitSec = 0;
            bool stdinStop = false;
            bool stdinSecret = false;
            bool stdinPassword = false;
            string roomId = "";
            string masterSteam = "";
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "-devseed") { devSeed = true; continue; }
                if (args[i] == "-stdinstop") { stdinStop = true; continue; }
                if (args[i] == "-stdinsecret") { stdinSecret = true; continue; }
                if (args[i] == "-stdinpassword") { stdinPassword = true; continue; }
                if (i + 1 >= args.Length) break;
                if (args[i] == "-port" && int.TryParse(args[i + 1], out int p)) port = p;
                else if (args[i] == "-password") password = args[i + 1];
                else if (args[i] == "-gameversion") gameVersion = args[i + 1];
                else if (args[i] == "-mastername") masterName = args[i + 1];
                else if (args[i] == "-emptyexit" && int.TryParse(args[i + 1], out int e)) emptyExitSec = Math.Max(0, e);
                else if (args[i] == "-logfile") logFile = args[i + 1];
                else if (args[i] == "-nojoinexit" && int.TryParse(args[i + 1], out int nj)) noJoinExitSec = Math.Max(0, nj);
                else if (args[i] == "-roomid") roomId = args[i + 1];
                else if (args[i] == "-mastersteam") masterSteam = args[i + 1];
            }

            BindProtocol();
            OpenLogFile(logFile, port);

            // 방 비밀값 — 명령줄 · 로그에 남지 않게 표준 입력 첫 줄로만 받는다(D11). 값은 출력하지 않는다.
            byte[] joinSecret = null;
            if (stdinSecret)
            {
                string line = null;
                try { line = Console.In.ReadLine(); } catch (Exception) { }
                if (line == null || !line.StartsWith("secret ", StringComparison.Ordinal))
                {
                    KitLog.Error(LogCategory.Transport, "[Server] 방 비밀값을 받지 못함(표준 입력 'secret …') — 종료");
                    return 3;
                }
                try { joinSecret = JoinToken.SecretFromText(line.Substring(7)); }
                catch (FormatException) { joinSecret = null; }
                if (joinSecret == null || joinSecret.Length < 16 || string.IsNullOrEmpty(roomId))
                {
                    KitLog.Error(LogCategory.Transport, "[Server] 방 비밀값 또는 -roomid 가 잘못됨 — 종료");
                    return 3;
                }
            }
            // 비밀방 비밀번호 — 명령줄 대신 표준 입력 다음 줄로(11-25, 보안 요구서 §3). 값은 출력하지 않는다.
            if (stdinPassword)
            {
                string line = null;
                try { line = Console.In.ReadLine(); } catch (Exception) { }
                string pw = null;
                if (line != null && line.StartsWith("password ", StringComparison.Ordinal))
                {
                    try { pw = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(line.Substring(9))); }
                    catch (FormatException) { pw = null; }
                }
                if (string.IsNullOrEmpty(pw))
                {
                    KitLog.Error(LogCategory.Transport, "[Server] 비밀번호를 받지 못함(표준 입력 'password …') — 종료");
                    return 3;
                }
                password = pw;
            }
            KitLog.Info(LogCategory.Transport,
                $"[Server] 시작 — port={port} password={(string.IsNullOrEmpty(password) ? "없음" : "있음")} " +
                $"protocol={NetworkConst.ProtocolVersion} 방 버전 기준={(string.IsNullOrEmpty(gameVersion) ? "첫 입장자" : BuildVersion.Describe(gameVersion))}" +
                (devSeed ? " devseed=on" : "") + (string.IsNullOrEmpty(masterName) ? "" : $" 방장 지정='{masterName}'") +
                (joinSecret != null ? $" 입장 토큰=요구 room={roomId}" + (string.IsNullOrEmpty(masterSteam) ? "" : $" 방장 steam={masterSteam}") : ""));

            var transport = new LiteNetLibTransport(new TransportConfig()) { EnableTrafficStats = true };   // 용량 산정 — 상태 줄 '[Server] 자원'
            var room = new ServerRoom(transport, new ServerRoomConfig
            {
                Password = password,
                GameVersion = gameVersion,
                AllowClientSeed = devSeed,
                ReservedMasterName = masterName,
                JoinSecret = joinSecret,
                RoomId = roomId,
                ReservedMasterSteamId = masterSteam,
            });

            if (!transport.StartServer(port))
            {
                KitLog.Error(LogCategory.Transport, $"[Server] 포트 {port} 열기 실패 — 종료");
                return 1;
            }

            var quit = new ManualResetEventSlim(false);
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; quit.Set(); };
            room.RoomEmptyAfterGame += () => quit.Set();   // 판이 끝나 전원이 나갔다 → 프로세스 종료
            if (stdinStop) StartStdinStopReader(quit);

            // 빈 로비 종료 — 사람이 있다가 전원 나간 경우만 센다(아무도 안 들어온 처음 대기는 세지 않는다: 방장 접속 전에 끝나면 안 된다)
            Stopwatch emptySince = null;
            room.LobbyEmptied += () => { if (emptyExitSec > 0) emptySince = Stopwatch.StartNew(); };
            room.LobbyOccupied += () => emptySince = null;

            // [H3-DSd 11-25] 방 배정 관리자가 읽는 상태 줄 — '@state ' 로 시작한다(관리자 RoomTable.OnServerLine).
            //   빈 방은 방장의 '계정당 방 수' 에서 빼고, 같은 방장이 새 방을 만들면 관리자가 정리한다.
            //   (실측: 방에서 나간 뒤 다시 만들면 빈 로비 60초 동안 이전 방이 제한을 차지해 too_many_rooms)
            room.LobbyEmptied += () => KitLog.Info(LogCategory.Transport, "@state empty");
            room.LobbyOccupied += () => KitLog.Info(LogCategory.Transport, "@state occupied");

            // 아무도 안 온 서버 종료 — 방을 만들어 놓고 아무도 접속하지 않으면 포트 · 메모리만 잡고 남는다(H3-DSd).
            //   빈 로비 종료(-emptyexit)는 '누가 있다가 나간 경우'만 세므로 이 경우를 못 잡는다.
            bool everJoined = false;
            room.LobbyOccupied += () => everJoined = true;
            var sinceStart = Stopwatch.StartNew();

            var status = Stopwatch.StartNew();
            var usage = new ResourceMeter(transport);
            while (!quit.IsSet)
            {
                transport.Poll();
                room.Update();   // [H3-DSb] 입장 전 시간 초과 · 거절 후 남은 접속 정리
                if (status.ElapsedMilliseconds >= StatusIntervalMs)
                {
                    status.Restart();
                    KitLog.Info(LogCategory.Transport, "[Server] " + room.Describe());
                    KitLog.Info(LogCategory.Transport, "[Server] 자원 " + usage.Sample(room.State == ServerRoom.RoomState.InGame, room.ConnectedCount));
                }
                if (emptySince != null && emptySince.Elapsed.TotalSeconds >= emptyExitSec)
                {
                    KitLog.Info(LogCategory.Transport, $"[Server] 로비가 {emptyExitSec}초 동안 비어 종료");
                    break;
                }
                if (noJoinExitSec > 0 && !everJoined && sinceStart.Elapsed.TotalSeconds >= noJoinExitSec)
                {
                    KitLog.Info(LogCategory.Transport, $"[Server] 기동 후 {noJoinExitSec}초 동안 아무도 입장하지 않아 종료");
                    break;
                }
                quit.Wait(PollIntervalMs);
            }

            KitLog.Info(LogCategory.Transport, "[Server] 자원 합계 " + usage.Summary());
            KitLog.Info(LogCategory.Transport, "[Server] 종료 중");
            transport.Stop(disconnectPeers: true);
            lock (LogLock) { _logFile?.Dispose(); _logFile = null; }
            return 0;
        }

        /// <summary>
        /// [H3-DSd] 방 배정 관리자의 정상 종료 신호 — 표준 입력 "stop" 한 줄. 프로세스를 그냥 죽이면 접속자는 끊김 판정(10초)까지 모른다.
        /// <para>🔑 입력이 끊기면(관리자가 죽음) 아무것도 하지 않고 읽기만 멈춘다 — 관리자가 죽어도 판은 계속돼야 한다.</para>
        /// </summary>
        private static void StartStdinStopReader(ManualResetEventSlim quit)
        {
            var t = new Thread(() =>
            {
                try
                {
                    string line;
                    while ((line = Console.In.ReadLine()) != null)
                    {
                        if (line.Trim() == "stop")
                        {
                            KitLog.Info(LogCategory.Transport, "[Server] 종료 신호(stdin) 받음 — 접속자에게 알리고 종료");
                            quit.Set();
                            return;
                        }
                    }
                }
                catch (Exception) { /* 입력 통로 오류 — 종료 신호만 못 받을 뿐 서버는 계속 */ }
            }) { IsBackground = true, Name = "stdin-stop" };
            t.Start();
        }

        /// <summary>
        /// 콘솔 출력을 파일에도 남긴다. 경로가 비면 실행 폴더 Logs\ 에 시각 · 포트 이름으로 만들고 오래된 것은 지운다(최근 <see cref="KeepLogFiles"/>개).
        /// "none" 이면 파일을 만들지 않는다. 열기에 실패해도 서버는 돈다(콘솔만).
        /// </summary>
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
                    path = Path.Combine(dir, $"server_{DateTime.Now:yyyyMMdd_HHmmss}_p{port}.log");
                }
                else
                {
                    string dir = Path.GetDirectoryName(Path.GetFullPath(path));
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                }
                var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
                _logFile = new StreamWriter(fs, new System.Text.UTF8Encoding(false)) { AutoFlush = true };
                KitLog.Info(LogCategory.Transport, $"[Server] 로그 파일 {path}");
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"[Server] 로그 파일 열기 실패 — 콘솔만 씀: {e.Message}");
            }
        }

        private static void PruneLogs(string dir)
        {
            var files = new DirectoryInfo(dir).GetFiles("server_*.log");
            if (files.Length < KeepLogFiles) return;
            Array.Sort(files, (a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));   // 새 것부터
            for (int i = KeepLogFiles - 1; i < files.Length; i++)
            {
                try { files[i].Delete(); } catch { /* 다른 서버가 쓰는 중이면 다음에 */ }
            }
        }

        /// <summary>공용 어셈블리에 서버 쪽 값을 꽂는다 — Unity 쪽 <c>ProtocolUnityBinding</c> 과 같은 자리.</summary>
        private static void BindProtocol()
        {
            KitLog.Sink = (channel, level, message) =>
            {
                var w = level == LogLevel.Info ? Console.Out : Console.Error;
                string tag = level == LogLevel.Info ? "" : $"[{level}] ";
                string line = $"{DateTime.Now:HH:mm:ss.fff} {tag}{message}";
                // 🔑 [H3-DSd] 출력 통로가 끊겨도 서버는 계속 돈다 — 방 배정 관리자가 출력을 받다가 죽으면 쓰기가 실패할 수 있다(예방책.
                //   2026-11-25 시험에서 관리자를 죽여도 서버는 살아 있었다). 한 번 실패하면 콘솔은 접고 파일 로그만 쓴다.
                if (!_consoleBroken)
                {
                    try { w.WriteLine(line); }
                    catch (IOException) { _consoleBroken = true; }
                }
                lock (LogLock) { _logFile?.WriteLine(line); }
            };
            WordFilter.BaseDirectory = Path.Combine(AppContext.BaseDirectory, "StreamingAssets");
            BuildVersion.AppVersion = typeof(Program).Assembly.GetName().Version?.ToString() ?? "";
        }
    }
}
