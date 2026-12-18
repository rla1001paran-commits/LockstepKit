// [H3-DSd · H3-DSb] 방 배정 관리자 + 입장 토큰 회귀 시험 (2026-11-25) — 서버 · 관리자를 Release 빌드한 뒤:
//   dotnet build -c Release
//   dotnet bin/Release/net10.0/LockstepKit.AllocTest.dll ../../LockstepKit.RoomAllocator/bin/Release/net10.0/LockstepKit.RoomAllocator.dll [1|2|3|all]
// 1단계(약 36초): 방 3개 동시 · 포트 소진 · 판 끝 포트 재사용 · 충돌 무재시작 · 아무도 안 옴 · 드레인 · 판 길이 상한(정상 종료 신호)
// 2단계(약 5초):  사용 중 포트 건너뛰기 · 계정당 방/요청 제한 · 관리자가 죽어도 서버 계속
// 3단계(약 6초):  입장 토큰 — 티켓 없음/틀림 401 · 토큰 없음/위조/다른 방 거절 · Steam ID 로 방장 · 같은 계정 중복 거절 · 만료 · 없는 방
// 4단계(약 12초): 가짜 Steam 으로 -auth steam 경로 — 키 없으면 시작 거부 · 키는 헤더로(주소에 없음) · 성공(steamid 문자열/숫자) ·
//                 error · 403 · publisherbanned · 시간 초과 · 깨진 응답 · result≠OK → 전부 401 · 16진 아닌 티켓은 Steam 을 부르지 않음
// 5단계(약 5초):  방에서 나와 바로 새 방 — 빈 방은 계정 제한에서 빼고 이전 빈 방 정리
// 6단계(약 10초): 비밀방 비밀번호 표준 입력(틀림 거절 · 맞음 입장 · 로그에 값 없음) · 관리자 재시작 → 살아 있는 방만 다시 붙임 ·
//                 다시 붙인 방에 새 참가 토큰 · 그 포트 피해 새 배정 · 강제 회수 (포트 7706 · 7910-7912, 로그 폴더는 임시 폴더)
// 1~3단계는 -auth dev (티켓 = "dev:<SteamID>"). 4단계의 가짜 Steam 응답 형식은 우리 예상일 뿐 — 실제 형식은 키 발급 뒤 1회 확인.
// 포트 7701-7704(HTTP) · 7710(가짜 Steam) · 7930-7931 · 7940-7941 · 7950-7952 · 7960-7961(UDP). 판정 줄 PASS/FAIL, 마지막 ALL PASS.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LiteNetLib;
using LiteNetLib.Utils;
using LockstepKit.Protocol;
using LockstepKit.Protocol.Messages;
using LockstepKit.Protocol.Server;

class Client : INetEventListener
{
    public NetManager Nm; public NetPeer Peer; public bool Connected, Disconnected;
    public List<string> Responses = new List<string>();
    public Dictionary<string, bool> LastRosterIsHost = new Dictionary<string, bool>();
    public Client() { Nm = new NetManager(this) { DisconnectTimeout = 10000 }; Nm.Start(); }
    public void Connect(int port) => Peer = Nm.Connect("127.0.0.1", port, "LockstepKit");
    public void Join(string name, string token, string password = "")
    {
        var w = new NetDataWriter();
        MessageSerializer.WriteMessage(w, MessageType.JoinRequest, new JoinRequestMessage
        { PlayerName = name, Version = "dev", Password = password, ProtocolVersion = NetworkConst.ProtocolVersion, JoinToken = token });
        Peer.Send(w, DeliveryMethod.ReliableOrdered);
    }
    public void OnPeerConnected(NetPeer p) { Connected = true; }
    public void OnPeerDisconnected(NetPeer p, DisconnectInfo i) { Disconnected = true; }
    public void OnNetworkReceive(NetPeer p, NetPacketReader r, byte c, DeliveryMethod d)
    {
        var t = MessageSerializer.ReadMessageType(r);
        if (t == MessageType.JoinResponse)
        { var m = MessageSerializer.ReadData<JoinResponseMessage>(r); Responses.Add(m.Accepted ? "OK" : $"REJECT:code={m.RejectCode}:{m.RejectReason}"); }
        else if (t == MessageType.PlayerList)
        {
            var m = MessageSerializer.ReadData<PlayerListMessage>(r);
            LastRosterIsHost = (m.Players ?? Array.Empty<PlayerInfo>()).ToDictionary(x => x.PlayerName, x => x.IsHost);
        }
    }
    public void OnNetworkError(System.Net.IPEndPoint e, SocketError s) { }
    public void OnNetworkReceiveUnconnected(System.Net.IPEndPoint e, NetPacketReader r, UnconnectedMessageType t) { }
    public void OnNetworkLatencyUpdate(NetPeer p, int l) { }
    public void OnConnectionRequest(ConnectionRequest r) => r.Reject();
    public void OnMessageDelivered(NetPeer p, object u) { }
}

static class Program
{
    static readonly List<Client> All = new List<Client>();
    static readonly Stopwatch T = Stopwatch.StartNew();
    static int fails;
    static void Check(bool ok, string what) { Console.WriteLine($"{T.Elapsed.TotalSeconds,5:0.0}s {(ok ? "PASS" : "FAIL")}  {what}"); if (!ok) fails++; }
    static void Pump(double sec) { var end = T.Elapsed.TotalSeconds + sec; while (T.Elapsed.TotalSeconds < end) { foreach (var c in All.ToArray()) c.Nm.PollEvents(); Thread.Sleep(5); } }
    static Client JoinRoom(int port, string name, string token, string password = "") { var c = new Client(); All.Add(c); c.Connect(port); Pump(0.5); c.Join(name, token, password); Pump(0.5); return c; }
    static string First(Client c) => c.Responses.FirstOrDefault() ?? "(응답 없음)";
    static bool IsAlive(int pid) { if (pid == 0) return false; try { return !Process.GetProcessById(pid).HasExited; } catch (ArgumentException) { return false; } }
    static string ReadShared(string path)
    {
        using var fs = new System.IO.FileStream(path, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete);
        using var sr = new System.IO.StreamReader(fs, System.Text.Encoding.UTF8);
        return sr.ReadToEnd();
    }

    record Alloc(int Status, string RoomId, int Port, string Token, string Error);
    static Alloc Parse(int status, string body)
    {
        var j = JsonDocument.Parse(body).RootElement;
        string S(string k) => j.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : "";
        return new Alloc(status, S("roomId"), j.TryGetProperty("port", out var p) ? p.GetInt32() : 0, S("token"), S("error"));
    }
    static async Task<Alloc> Create(HttpClient http, string steamId, string ticket = null, string password = "")
    {
        var res = await http.PostAsJsonAsync("/v1/rooms", new { ticket = ticket ?? "dev:" + steamId, gameVersion = "dev", password });
        return Parse((int)res.StatusCode, await res.Content.ReadAsStringAsync());
    }
    static async Task<Alloc> JoinToken(HttpClient http, string roomId, string steamId, string ticket = null)
    {
        var res = await http.PostAsJsonAsync($"/v1/rooms/{roomId}/join", new { ticket = ticket ?? "dev:" + steamId });
        return Parse((int)res.StatusCode, await res.Content.ReadAsStringAsync());
    }
    static async Task<List<JsonElement>> Rooms(HttpClient http) =>
        JsonDocument.Parse(await http.GetStringAsync("/v1/rooms")).RootElement.EnumerateArray().ToList();

    static Process StartAllocator(string dll, int httpPort, string extra)
    {
        var psi = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8 };
        psi.ArgumentList.Add(dll);
        foreach (var a in ($"-listen http://127.0.0.1:{httpPort} -auth dev " + extra).Split(' ', StringSplitOptions.RemoveEmptyEntries)) psi.ArgumentList.Add(a);
        var p = Process.Start(psi);
        p.OutputDataReceived += (_, e) => { if (e.Data != null) Console.WriteLine("        | " + (e.Data.Length > 24 ? e.Data.Substring(24) : e.Data)); };
        p.ErrorDataReceived += (_, e) => { if (e.Data != null) Console.WriteLine("        ! " + e.Data); };
        p.BeginOutputReadLine(); p.BeginErrorReadLine();
        Thread.Sleep(2500);
        return p;
    }
    // 관리자를 끈다 — 시간 지정 대기(인자 없는 WaitForExit 은 서버가 물려받은 출력 통로 EOF 까지 기다린다)
    static void StopAllocator(Process p) { try { p.Kill(); } catch { } p.WaitForExit(3000); }

    static async Task<int> Main(string[] args)
    {
        string dll = args[0];
        string phase = args.Length > 1 ? args[1] : "all";

        if (phase == "all" || phase == "1")
        {
            Console.WriteLine("===== 1단계: 방 3개 · 포트 소진 · 판 끝 · 충돌 · 아무도 안 옴 · 드레인 · 판 길이 상한");
            var mgr = StartAllocator(dll, 7701, "-ports 7950-7952 -nojoin 5 -emptyexit 3 -maxlife 25 -perip 10 -perminute 100");
            var http = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:7701") };
            Check((await http.GetStringAsync("/health")).Contains("\"ok\":true"), "관리자 /health 응답");

            var three = await Task.WhenAll(Create(http, "1001"), Create(http, "1002"), Create(http, "1003"));
            Check(three.All(r => r.Status == 200 && r.Token.Length > 0) && three.Select(r => r.Port).Distinct().Count() == 3,
                $"방 3개 동시 요청 → 서로 다른 포트 {string.Join(",", three.Select(r => r.Port))} · 각자 입장 토큰");
            var a = JoinRoom(three[0].Port, "A", three[0].Token); var b = JoinRoom(three[1].Port, "B", three[1].Token); var c = JoinRoom(three[2].Port, "C", three[2].Token);
            Check(First(a) == "OK" && First(b) == "OK" && First(c) == "OK", "세 방 모두 토큰으로 입장 OK");

            var fourth = await Create(http, "1004");
            Check(fourth.Status == 503 && fourth.Error == "no_free_port", $"포트 3개 다 쓰면 4번째는 거절 → {fourth.Status} {fourth.Error}");

            a.Nm.DisconnectAll(); Pump(5);
            var rs = await Rooms(http);
            Check(rs.Count == 2, $"방 A 전원 나감 → 서버 스스로 종료 → 남은 방 {rs.Count} (기대 2)");
            var d = await Create(http, "1005");
            Check(d.Status == 200 && d.Port == three[0].Port, $"반납된 포트로 새 방 배정 → {d.Status} port={d.Port}");

            int pidB = rs.First(r => r.GetProperty("roomId").GetString() == three[1].RoomId).GetProperty("pid").GetInt32();
            Process.GetProcessById(pidB).Kill(); Pump(2);
            rs = await Rooms(http);
            Check(rs.All(r => r.GetProperty("roomId").GetString() != three[1].RoomId) && rs.Count == 2,
                $"방 B 서버 강제 종료(충돌 흉내) → 목록에서 빠지고 다시 띄우지 않음 (남은 {rs.Count})");

            Pump(5);   // D 는 아무도 안 들어옴 → nojoin 5초
            rs = await Rooms(http);
            Check(rs.Count == 1 && rs[0].GetProperty("roomId").GetString() == three[2].RoomId, $"아무도 안 온 방 D → 서버 스스로 종료 (남은 {rs.Count}, C 만)");

            await http.PostAsync("/v1/drain?on=1", null);
            var dr = await Create(http, "1006");
            Check(dr.Status == 503 && dr.Error == "draining", $"드레인 중 새 방 거절 → {dr.Status} {dr.Error}");
            rs = await Rooms(http);
            Check(rs.Count == 1, "드레인 중에도 진행 중인 방 C 는 그대로");
            await http.PostAsync("/v1/drain?on=0", null);

            Pump(Math.Max(0, 36 - T.Elapsed.TotalSeconds));
            rs = await Rooms(http);
            Check(rs.Count == 0 && c.Disconnected, $"판 길이 상한 25초 → 관리자가 방 C 를 끔 (남은 {rs.Count}, C 접속 끊김={c.Disconnected})");
            StopAllocator(mgr);
        }

        if (phase == "all" || phase == "2")
        {
            Console.WriteLine("===== 2단계: 사용 중 포트 건너뛰기 · 요청 제한 · 관리자가 죽어도 판은 계속");
            using var squat = new UdpClient(7960);
            var mgr = StartAllocator(dll, 7702, "-ports 7960-7961 -nojoin 60 -perip 1 -perminute 3");
            var http = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:7702") };
            var r1 = await Create(http, "2001");
            Check(r1.Status == 200 && r1.Port == 7961, $"7960 이 사용 중 → 건너뛰고 7961 배정 → {r1.Status} port={r1.Port}");
            var r2 = await Create(http, "2001");
            Check(r2.Status == 429 && r2.Error == "too_many_rooms", $"같은 계정 동시 방 상한 1 → {r2.Status} {r2.Error}");
            await Create(http, "2001");
            var r4 = await Create(http, "2001");
            Check(r4.Status == 429 && r4.Error == "too_many_requests", $"같은 계정 분당 요청 3회 초과 → {r4.Status} {r4.Error}");

            var rs = await Rooms(http);
            int pid = rs.Count > 0 ? rs[0].GetProperty("pid").GetInt32() : 0;
            StopAllocator(mgr); Pump(1);
            Check(IsAlive(pid), $"관리자 강제 종료 → 서버 프로세스는 살아 있음 (pid={pid})");
            var m = JoinRoom(7961, "M", r1.Token); Pump(2);
            bool alive = IsAlive(pid);
            Check(alive && First(m) == "OK", $"관리자가 죽은 뒤에도 이미 받은 토큰으로 입장 · 서버 계속 (살아 있음={alive}, 응답={First(m)})");
            try { Process.GetProcessById(pid).Kill(); } catch { }
        }

        if (phase == "all" || phase == "3")
        {
            Console.WriteLine("===== 3단계: 입장 토큰 (D11)");
            // 토큰 형식 자체 — 공용 JoinToken (관리자 · 서버가 같은 원본)
            var sec = LockstepKit.Protocol.Server.JoinToken.NewSecret(); long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            string tk = LockstepKit.Protocol.Server.JoinToken.Create(sec, "r1", "76561198000000001", now + 120);
            Check(LockstepKit.Protocol.Server.JoinToken.Verify(sec, "r1", tk, now, out var sid) == LockstepKit.Protocol.Server.JoinToken.Result.Ok && sid == "76561198000000001", "토큰 형식: 정상 → Ok + Steam ID");
            Check(LockstepKit.Protocol.Server.JoinToken.Verify(sec, "r2", tk, now, out _) == LockstepKit.Protocol.Server.JoinToken.Result.WrongRoom, "토큰 형식: 다른 방 → WrongRoom");
            Check(LockstepKit.Protocol.Server.JoinToken.Verify(LockstepKit.Protocol.Server.JoinToken.NewSecret(), "r1", tk, now, out _) == LockstepKit.Protocol.Server.JoinToken.Result.BadSignature, "토큰 형식: 다른 비밀값 → BadSignature");
            Check(LockstepKit.Protocol.Server.JoinToken.Verify(sec, "r1", tk, now + 120 + LockstepKit.Protocol.Server.JoinToken.ClockSkewSec + 1, out _) == LockstepKit.Protocol.Server.JoinToken.Result.Expired, "토큰 형식: 만료 + 허용 30초 지남 → Expired");
            Check(LockstepKit.Protocol.Server.JoinToken.Verify(sec, "r1", "garbage", now, out _) == LockstepKit.Protocol.Server.JoinToken.Result.Malformed, "토큰 형식: 깨진 값 → Malformed");

            var mgr = StartAllocator(dll, 7703, "-ports 7940-7941 -nojoin 60");
            var http = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:7703") };
            var noTicket = await Create(http, "", ticket: "");
            var badTicket = await Create(http, "", ticket: "xyz");
            Check(noTicket.Status == 401 && badTicket.Status == 401, $"티켓 없음 · 틀린 티켓 → 관리자가 거절 ({noTicket.Status}, {badTicket.Status})");

            var room = await Create(http, "3001");                       // 방장 = 3001
            Check(room.Status == 200 && room.Token.Length > 0, $"방 만들기 → 방장 토큰 발급 (port={room.Port})");

            var noTok = JoinRoom(room.Port, "NoToken", "");
            Check(First(noTok).StartsWith("REJECT:code=4"), $"토큰 없이 서버 입장 → 거절 AuthFailed ({First(noTok)})");
            string forged = room.Token.Substring(0, room.Token.Length - 2) + (room.Token.EndsWith("AA") ? "BB" : "AA");
            var bad = JoinRoom(room.Port, "Forged", forged);
            Check(First(bad).StartsWith("REJECT:code=4"), $"위조 토큰 → 거절 ({First(bad)})");

            var guestTok = await JoinToken(http, room.RoomId, "3002");
            var guest = JoinRoom(room.Port, "Guest", guestTok.Token);       // 방장보다 먼저 들어온다
            Check(guestTok.Status == 200 && First(guest) == "OK", $"참가 토큰 받아 입장 → OK ({First(guest)})");
            var master = JoinRoom(room.Port, "Master", room.Token); Pump(0.5);
            bool guestHost = guest.LastRosterIsHost.TryGetValue("Guest", out var gh) && gh;
            bool masterHost = guest.LastRosterIsHost.TryGetValue("Master", out var mh) && mh;
            Check(First(master) == "OK" && masterHost && !guestHost,
                $"방장은 먼저 들어온 사람이 아니라 방 만든 Steam ID (Master 방장={masterHost}, Guest 방장={guestHost})");

            var dupTok = await JoinToken(http, room.RoomId, "3002");
            var dup = JoinRoom(room.Port, "GuestAgain", dupTok.Token);
            Check(First(dup).StartsWith("REJECT:code=4"), $"같은 Steam 계정 두 번째 접속 → 거절 ({First(dup)})");

            var other = await Create(http, "3003");
            var otherTok = await JoinToken(http, other.RoomId, "3004");
            var wrong = JoinRoom(room.Port, "WrongRoom", otherTok.Token);
            Check(First(wrong).StartsWith("REJECT:code=4"), $"다른 방 토큰으로 이 방 입장 → 거절 ({First(wrong)})");

            var nf = await JoinToken(http, "deadbeef", "3005");
            Check(nf.Status == 404, $"없는 방 참가 토큰 → 404 ({nf.Error})");

            foreach (var r in await Rooms(http)) { try { Process.GetProcessById(r.GetProperty("pid").GetInt32()).Kill(); } catch { } }
            StopAllocator(mgr);
        }

        if (phase == "all" || phase == "4")
        {
            Console.WriteLine("===== 4단계: 가짜 Steam 으로 -auth steam 경로");
            // 키 없이 steam 모드 → 시작 거부(종료 코드 2)
            var psi = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            psi.ArgumentList.Add(dll);
            foreach (var a in "-listen http://127.0.0.1:7704 -auth steam".Split(' ')) psi.ArgumentList.Add(a);
            psi.Environment.Remove("LOCKSTEP_STEAM_WEBAPI_KEY");
            using (var noKey = Process.Start(psi))
            {
                bool exited = noKey.WaitForExit(8000);
                Check(exited && noKey.ExitCode == 2, $"키 없이 -auth steam → 관리자가 시작을 거부 (종료 코드 {(exited ? noKey.ExitCode : -999)})");
                if (!exited) noKey.Kill();
            }

            const string testKey = "TESTKEY0000NOTREAL0000";
            string keyFile = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"fake_key_{Environment.ProcessId}.txt");
            System.IO.File.WriteAllText(keyFile, testKey);
            using var fake = new FakeSteam(7710);
            var mgr = StartAllocator(dll, 7704, $"-auth steam -keyfile {keyFile} -steamapi {fake.Endpoint(7710)} -ports 7930-7931 -nojoin 60");
            var http = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:7704") };
            try
            {
                var room = await Create(http, "", ticket: "AA01");
                Check(room.Status == 200 && room.Token.Length > 0, $"성공 응답(steamid 문자열) → 방 생성 · 토큰 ({room.Status} {room.Error})");
                fake.Requests.TryPeek(out var first);
                Check(first != null && first.KeyHeader == testKey && !first.Query.Contains("key=") && !first.Query.Contains(testKey),
                    "키는 x-webapi-key 헤더로만 가고 요청 주소에는 없다");
                Check(first != null && first.Query.Contains("appid=480") && first.Query.Contains("identity=lockstep-room") && first.Path.EndsWith("/AuthenticateUserTicket/v1/"),
                    $"요청 인자 appid · identity · 경로 ({first?.Path}?{first?.Query})");

                var guestTok = await JoinToken(http, room.RoomId, "", ticket: "AA02");
                Check(guestTok.Status == 200, $"성공 응답(steamid 숫자) → 참가 토큰 ({guestTok.Status} {guestTok.Error})");
                var guest = JoinRoom(room.Port, "Guest", guestTok.Token);
                var master = JoinRoom(room.Port, "Master", room.Token); Pump(0.5);
                bool masterHost = guest.LastRosterIsHost.TryGetValue("Master", out var mh) && mh;
                Check(First(guest) == "OK" && First(master) == "OK" && masterHost, $"두 토큰으로 서버 입장 · 방 만든 Steam ID 가 방장 ({First(guest)}, {First(master)}, 방장={masterHost})");

                foreach (var (tk, what) in new[] { ("AA03", "error 응답"), ("AA04", "HTTP 403"), ("AA05", "publisherbanned"), ("AA07", "깨진 JSON"), ("AA08", "result≠OK") })
                {
                    var r = await JoinToken(http, room.RoomId, "", ticket: tk);
                    Check(r.Status == 401 && r.Token == "", $"{what} → 401 · 토큰 없음 ({r.Status} {r.Error})");
                }
                var sw = Stopwatch.StartNew();
                var slow = await JoinToken(http, room.RoomId, "", ticket: "AA06");
                Check(slow.Status == 401 && sw.Elapsed.TotalSeconds < 6.5, $"Steam 응답 7초 지연 → 관리자 5초 시간 초과 · 401 ({slow.Status}, {sw.Elapsed.TotalSeconds:0.0}초)");

                int before = fake.Requests.Count;
                var junk = await JoinToken(http, room.RoomId, "", ticket: "zz-not-hex");
                Check(junk.Status == 401 && fake.Requests.Count == before, $"16진이 아닌 티켓 → Steam 을 부르지 않고 401 (가짜 Steam 요청 수 {before}→{fake.Requests.Count})");

                foreach (var rr in await Rooms(http)) { try { Process.GetProcessById(rr.GetProperty("pid").GetInt32()).Kill(); } catch { } }
            }
            finally
            {
                StopAllocator(mgr);
                try { System.IO.File.Delete(keyFile); } catch { }
            }
        }

        if (phase == "all" || phase == "5")
        {
            Console.WriteLine("===== 5단계: 방에서 나와 바로 새 방 (빈 방은 계정 제한에서 뺌 · 이전 빈 방 정리)");
            // 11-25 실측: 나간 방이 빈 로비 60초 동안 계정당 방 수를 차지해 too_many_rooms → '방이 안 만들어진다'
            var mgr = StartAllocator(dll, 7705, "-ports 7920-7922 -perip 1 -perminute 100 -emptyexit 60 -nojoin 60");
            var http = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:7705") };
            try
            {
                var r1 = await Create(http, "5001");
                var c1 = JoinRoom(r1.Port, "P5", r1.Token);
                c1.Nm.DisconnectAll(); Pump(1.5);
                var rs = await Rooms(http);
                bool r1Empty = rs.Any(x => x.GetProperty("roomId").GetString() == r1.RoomId && x.GetProperty("empty").GetBoolean());
                Check(First(c1) == "OK" && r1Empty, $"방 만들고 들어갔다 나감 → 서버가 빈 방으로 알림 (empty={r1Empty})");

                var r2 = await Create(http, "5001");
                Check(r2.Status == 200, $"같은 계정 바로 새 방 → 빈 방은 제한에서 빠져 성공 ({r2.Status} {r2.Error})");
                Pump(3);
                rs = await Rooms(http);
                Check(rs.Count == 1 && rs[0].GetProperty("roomId").GetString() == r2.RoomId, $"이전 빈 방은 관리자가 정리 (남은 방 {rs.Count})");

                var r3 = await Create(http, "5001");
                Check(r3.Status == 429 && r3.Error == "too_many_rooms", $"아직 아무도 안 들어온 방은 제한에 포함 → 세 번째는 거절 ({r3.Status} {r3.Error})");

                foreach (var rr in await Rooms(http)) { try { Process.GetProcessById(rr.GetProperty("pid").GetInt32()).Kill(); } catch { } }
            }
            finally { StopAllocator(mgr); }
        }

        if (phase == "all" || phase == "6")
        {
            Console.WriteLine("===== 6단계: 비밀방 비밀번호 표준 입력 · 관리자 재시작 때 기존 서버 다시 찾기");
            // 로그 폴더를 따로 써서 상태 파일이 다른 단계 · 다른 관리자와 섞이지 않게 한다
            string logDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "alloctest6_" + Environment.ProcessId);
            string args6 = $"-ports 7910-7912 -nojoin 60 -emptyexit 60 -perip 10 -perminute 100 -logdir {logDir}";
            var mgr = StartAllocator(dll, 7706, args6);
            var http = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:7706") };
            var pids = new List<int>();
            try
            {
                const string pw = "비번 1\"2'3";   // 공백 · 따옴표 · 한글 — 표준 입력 base64 로 그대로 넘어가야 한다
                var r = await Create(http, "6001", password: pw);
                Check(r.Status == 200, $"비밀방 배정 ({r.Status} {r.Error})");
                var bad = JoinRoom(r.Port, "P6bad", r.Token, "틀림");
                var good = JoinRoom(r.Port, "P6", r.Token, pw);
                Check(First(bad).StartsWith("REJECT") && First(good) == "OK", $"비밀번호 표준 입력 전달 — 틀린 비번 거절 · 맞는 비번 입장 ({First(bad)} / {First(good)})");
                string roomLog = System.IO.Directory.GetFiles(System.IO.Path.Combine(logDir, "rooms"), $"room_*_{r.RoomId}_p*.log").FirstOrDefault();
                string logText = roomLog == null ? "" : ReadShared(roomLog);
                Check(logText.Contains("password=있음") && !logText.Contains(pw), "서버가 비밀번호를 받았다고 기록 · 값은 로그에 없음");

                var r2 = await Create(http, "6003");
                foreach (var x in await Rooms(http)) pids.Add(x.GetProperty("pid").GetInt32());
                int pid2 = (await Rooms(http)).First(x => x.GetProperty("roomId").GetString() == r2.RoomId).GetProperty("pid").GetInt32();

                // 관리자를 죽이고, 꺼져 있는 동안 방 하나(r2)가 끝난다 → 다시 켜면 살아 있는 r 만 다시 붙어야 한다
                StopAllocator(mgr);
                try { Process.GetProcessById(pid2).Kill(); } catch { }
                Pump(1);
                mgr = StartAllocator(dll, 7706, args6);
                var rs = await Rooms(http);
                bool adopted = rs.Count == 1 && rs[0].GetProperty("roomId").GetString() == r.RoomId && rs[0].GetProperty("adopted").GetBoolean();
                Check(adopted, $"관리자 재시작 → 살아 있는 방만 다시 붙임 (방 {rs.Count}개, 끝난 방은 빠짐)");

                var jt = await JoinToken(http, r.RoomId, "6002");
                var late = JoinRoom(jt.Port, "P6late", jt.Token, pw);
                Check(jt.Status == 200 && First(late) == "OK", $"다시 붙인 방에 새 참가 토큰 → 입장 ({jt.Status} {First(late)})");

                var c2 = await Create(http, "6004");
                Check(c2.Status == 200 && c2.Port != r.Port, $"다시 붙인 방의 포트는 피해서 새 방 배정 (port={c2.Port}, 기존 {r.Port})");
                foreach (var x in await Rooms(http)) pids.Add(x.GetProperty("pid").GetInt32());

                int pid1 = rs[0].GetProperty("pid").GetInt32();
                var del = await http.DeleteAsync($"/v1/rooms/{r.RoomId}");
                Pump(2);
                bool gone = !(await Rooms(http)).Any(x => x.GetProperty("roomId").GetString() == r.RoomId);
                Check(del.IsSuccessStatusCode && !IsAlive(pid1) && gone, $"다시 붙인 방 회수(강제 종료) → 프로세스 끝 · 목록에서 빠짐 (alive={IsAlive(pid1)}, 목록={!gone})");
            }
            finally
            {
                StopAllocator(mgr);
                foreach (int p in pids) { try { Process.GetProcessById(p).Kill(); } catch { } }
                Pump(1);
                try { System.IO.Directory.Delete(logDir, true); } catch { }
            }
        }

        foreach (var c in All) c.Nm.Stop();
        Console.WriteLine(fails == 0 ? "ALL PASS" : $"FAIL {fails}");
        return fails;
    }
}
