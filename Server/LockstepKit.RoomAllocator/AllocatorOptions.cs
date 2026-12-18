namespace LockstepKit.RoomAllocator
{
    /// <summary>
    /// 실행 인자 — 운영 값은 전부 여기서 받는다(코드에 박지 않는다).
    ///
    /// <code>
    /// -listen &lt;url&gt;        HTTP 수신 주소            기본 http://0.0.0.0:7700
    /// -publichost &lt;주소&gt;   클라에게 돌려줄 서버 주소   기본 127.0.0.1 (공인 IP 또는 도메인으로 바꾼다)
    /// -ports &lt;시작-끝&gt;     게임 서버 UDP 포트 범위     기본 7800-7899 (방화벽에 이 범위를 연다)
    /// -server &lt;dll&gt;       데디 서버 dll 경로          기본 = 옆 폴더의 Release 빌드
    /// -dotnet &lt;경로&gt;       dotnet 실행 파일            기본 dotnet
    /// -logdir &lt;폴더&gt;       관리자 · 방 로그 폴더       기본 실행 폴더 Logs
    /// -nojoin &lt;초&gt;        아무도 안 온 서버 종료      기본 180  (서버 인자 -nojoinexit)
    /// -emptyexit &lt;초&gt;     빈 로비 종료               기본 60   (서버 인자 -emptyexit)
    /// -maxlife &lt;초&gt;       판 길이 상한(강제 회수)     기본 10800 (3시간)
    /// -perip &lt;n&gt;          주소당 동시에 살아 있는 방  기본 2
    /// -perminute &lt;n&gt;      계정당 분당 방 만들기 요청  기본 6
    /// -auth steam|dev      티켓 확인 방식              기본 steam (dev = 'dev:&lt;SteamID&gt;' 를 믿음 — 로컬 시험 전용)
    /// -appid &lt;n&gt;          Steam App ID                기본 480
    /// -keyfile &lt;경로&gt;      퍼블리셔 Web API 키 파일    없으면 환경 변수 LOCKSTEP_STEAM_WEBAPI_KEY (명령줄에 키를 직접 받지 않는다)
    /// -identity &lt;s&gt;       티켓 용도 문자열            기본 lockstep-room (클라 GetAuthTicketForWebApi 와 같아야 한다)
    /// -tokenttl &lt;초&gt;       입장 토큰 유효 시간         기본 120
    /// -steamapi &lt;url&gt;      [시험 전용] Steam 확인 주소 바꾸기 — 가짜 Steam 서버로 -auth steam 경로를 키 없이 시험할 때만
    /// -showconsole         [로컬 시험 전용 · Windows] 방마다 그 방 서버 로그를 실시간으로 보여 주는 콘솔 창을 띄운다(방이 끝나면 10초 뒤 닫힘)
    /// </code>
    /// <para>요청 제한(-perip · -perminute)은 인증 뒤 <b>Steam ID 기준</b>이다(D11). 인증 전 단계는 IP 당 분당 60회로 Steam 호출을 보호한다.</para>
    /// </summary>
    public sealed class AllocatorOptions
    {
        public string Listen = "http://0.0.0.0:7700";
        public string PublicHost = "127.0.0.1";
        public int PortFirst = 7800;
        public int PortLast = 7899;
        public string ServerDll = "";
        public string Dotnet = "dotnet";
        public string LogDir = "";
        public int NoJoinSec = 180;
        public int EmptyExitSec = 60;
        public int MaxLifeSec = 3 * 60 * 60;
        public int PerIpRooms = 2;
        public int PerIpPerMinute = 6;
        public string Auth = "steam";
        public string AppId = "480";
        public string KeyFile = "";
        public string Identity = "lockstep-room";
        public int TokenTtlSec = 120;
        public string SteamApi = "";
        public bool ShowConsole;

        public static AllocatorOptions Parse(string[] args)
        {
            var o = new AllocatorOptions();
            o.ShowConsole = Array.IndexOf(args, "-showconsole") >= 0;   // 값 없는 인자 — 아래 '이름 값' 짝 읽기와 따로 본다
            for (int i = 0; i + 1 < args.Length; i++)
            {
                if (args[i] == "-showconsole") continue;
                string v = args[i + 1];
                switch (args[i])
                {
                    case "-listen": o.Listen = v; i++; break;
                    case "-publichost": o.PublicHost = v; i++; break;
                    case "-ports":
                        var parts = v.Split('-');
                        if (parts.Length == 2 && int.TryParse(parts[0], out int a) && int.TryParse(parts[1], out int b) && a > 0 && b >= a && b <= 65535)
                        { o.PortFirst = a; o.PortLast = b; }
                        else throw new ArgumentException($"-ports 형식 오류: '{v}' (예: 7800-7899)");
                        i++; break;
                    case "-server": o.ServerDll = v; i++; break;
                    case "-dotnet": o.Dotnet = v; i++; break;
                    case "-logdir": o.LogDir = v; i++; break;
                    case "-nojoin": o.NoJoinSec = ParseNonNegative(args[i], v); i++; break;
                    case "-emptyexit": o.EmptyExitSec = ParseNonNegative(args[i], v); i++; break;
                    case "-maxlife": o.MaxLifeSec = ParseNonNegative(args[i], v); i++; break;
                    case "-perip": o.PerIpRooms = ParseNonNegative(args[i], v); i++; break;
                    case "-perminute": o.PerIpPerMinute = ParseNonNegative(args[i], v); i++; break;
                    case "-auth":
                        if (v != "steam" && v != "dev") throw new ArgumentException($"-auth 는 steam 또는 dev: '{v}'");
                        o.Auth = v; i++; break;
                    case "-appid": o.AppId = v; i++; break;
                    case "-keyfile": o.KeyFile = v; i++; break;
                    case "-identity": o.Identity = v; i++; break;
                    case "-tokenttl": o.TokenTtlSec = Math.Max(1, ParseNonNegative(args[i], v)); i++; break;
                    case "-steamapi": o.SteamApi = v; i++; break;
                }
            }

            if (string.IsNullOrEmpty(o.ServerDll))
            {
                // 저장소 배치 기준: Server/LockstepKit.RoomAllocator/bin/Release/net10.0/ → Server/LockstepKit.DedicatedServer/bin/Release/net10.0/
                o.ServerDll = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
                    "..", "..", "..", "..", "LockstepKit.DedicatedServer", "bin", "Release", "net10.0", "LockstepKit.DedicatedServer.dll"));
            }
            if (string.IsNullOrEmpty(o.LogDir)) o.LogDir = Path.Combine(AppContext.BaseDirectory, "Logs");
            return o;
        }

        private static int ParseNonNegative(string name, string v)
        {
            if (int.TryParse(v, out int n) && n >= 0) return n;
            throw new ArgumentException($"{name} 는 0 이상의 정수여야 한다: '{v}'");
        }

        public string Describe() =>
            $"listen={Listen} publichost={PublicHost} ports={PortFirst}-{PortLast} nojoin={NoJoinSec}s emptyexit={EmptyExitSec}s " +
            $"maxlife={MaxLifeSec}s perip={PerIpRooms} perminute={PerIpPerMinute} auth={Auth} tokenttl={TokenTtlSec}s{(ShowConsole ? " showconsole" : "")} server={ServerDll}";

        /// <summary>티켓 확인기 만들기. steam 인데 키가 없으면 예외(시작 거부) — 키 값은 어디에도 출력하지 않는다.</summary>
        public ITicketVerifier CreateVerifier()
        {
            if (Auth == "dev") return new DevTicketVerifier();
            string key = !string.IsNullOrEmpty(KeyFile) ? File.ReadAllText(KeyFile).Trim()
                       : Environment.GetEnvironmentVariable("LOCKSTEP_STEAM_WEBAPI_KEY")?.Trim();
            if (string.IsNullOrEmpty(key))
                throw new ArgumentException("퍼블리셔 Web API 키가 없다 — -keyfile <경로> 또는 환경 변수 LOCKSTEP_STEAM_WEBAPI_KEY (로컬 시험은 -auth dev)");
            return new SteamTicketVerifier(key, AppId, Identity, SteamApi);
        }
    }
}
