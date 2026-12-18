using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// [H3-DSb] 가짜 Steam <c>ISteamUserAuth/AuthenticateUserTicket</c> — 퍼블리셔 키 없이 관리자의 <c>-auth steam</c> 경로를 시험한다.
///
/// <para>⚠️ 응답 형식은 <b>우리가 예상한 것</b>(키 발급 안내 §4.2)이다. 실제 Steam 형식이 다르면 여기서는 드러나지 않는다 —
/// 키 발급 뒤 실제 호출 1회로 확인한다.</para>
///
/// 티켓(16진)에 따라 답이 정해져 있다:
/// <code>
/// AA01 성공(steamid 문자열)   AA02 성공(steamid 숫자)   AA03 error 응답   AA04 HTTP 403
/// AA05 publisherbanned        AA06 7초 지연(관리자 5초 시간 초과)   AA07 깨진 JSON   AA08 result != OK
/// </code>
/// 받은 요청은 <see cref="Requests"/> 에 남는다(키가 헤더로 왔는지 · 주소에 키가 없는지 확인용).
/// </summary>
sealed class FakeSteam : IDisposable
{
    public sealed record Req(string Path, string Query, string KeyHeader);

    public readonly ConcurrentQueue<Req> Requests = new ConcurrentQueue<Req>();
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new CancellationTokenSource();

    public FakeSteam(int port)
    {
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start();
        _ = Task.Run(AcceptLoop);
    }

    public string Endpoint(int port) => $"http://127.0.0.1:{port}/ISteamUserAuth/AuthenticateUserTicket/v1/";

    private async Task AcceptLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient c;
            try { c = await _listener.AcceptTcpClientAsync(_cts.Token); } catch { return; }
            _ = Task.Run(() => Handle(c));
        }
    }

    private async Task Handle(TcpClient c)
    {
        using (c)
        {
            var stream = c.GetStream();
            var buf = new byte[8192];
            var sb = new StringBuilder();
            while (!sb.ToString().Contains("\r\n\r\n"))
            {
                int n = await stream.ReadAsync(buf, 0, buf.Length);
                if (n <= 0) return;
                sb.Append(Encoding.ASCII.GetString(buf, 0, n));
            }
            string[] lines = sb.ToString().Split("\r\n");
            string target = lines[0].Split(' ')[1];
            int q = target.IndexOf('?');
            string path = q >= 0 ? target.Substring(0, q) : target, query = q >= 0 ? target.Substring(q + 1) : "";
            string key = null;
            foreach (var l in lines) if (l.StartsWith("x-webapi-key:", StringComparison.OrdinalIgnoreCase)) key = l.Substring(13).Trim();
            Requests.Enqueue(new Req(path, query, key));

            string ticket = "";
            foreach (var kv in query.Split('&')) if (kv.StartsWith("ticket=")) ticket = kv.Substring(7);

            int status = 200;
            string body;
            switch (ticket)
            {
                case "AA01": body = Ok("\"76561198000000101\""); break;
                case "AA02": body = Ok("76561198000000102"); break;
                case "AA03": body = "{\"response\":{\"error\":{\"errorcode\":101,\"errordesc\":\"Invalid ticket\"}}}"; break;
                case "AA04": status = 403; body = "<html>Forbidden</html>"; break;
                case "AA05": body = "{\"response\":{\"params\":{\"result\":\"OK\",\"steamid\":\"76561198000000105\",\"ownersteamid\":\"76561198000000105\",\"vacbanned\":false,\"publisherbanned\":true}}}"; break;
                case "AA06": await Task.Delay(7000); body = Ok("\"76561198000000106\""); break;
                case "AA07": body = "{\"response\":{\"params\":"; break;
                case "AA08": body = "{\"response\":{\"params\":{\"result\":\"Invalid\",\"steamid\":\"76561198000000108\"}}}"; break;
                default: body = "{\"response\":{\"error\":{\"errorcode\":3,\"errordesc\":\"Invalid parameter\"}}}"; break;
            }
            byte[] b = Encoding.UTF8.GetBytes(body);
            string head = $"HTTP/1.1 {status} {(status == 200 ? "OK" : "Forbidden")}\r\nContent-Type: application/json\r\nContent-Length: {b.Length}\r\nConnection: close\r\n\r\n";
            try
            {
                await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
                await stream.WriteAsync(b);
            }
            catch (System.IO.IOException) { /* 관리자가 시간 초과로 먼저 끊음 (AA06) */ }
        }
    }

    private static string Ok(string steamIdJson) =>
        "{\"response\":{\"params\":{\"result\":\"OK\",\"steamid\":" + steamIdJson + ",\"ownersteamid\":" + steamIdJson + ",\"vacbanned\":false,\"publisherbanned\":false}}}";

    public void Dispose() { _cts.Cancel(); _listener.Stop(); }
}
