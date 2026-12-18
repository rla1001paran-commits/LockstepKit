using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using LiteNetLib;
using LiteNetLib.Utils;
using LockstepKit.Protocol;
using LockstepKit.Protocol.Messages;

// [H3-DSb] 데디 서버 접속 정리 회귀 시험 (2026-11-25) — 서버를 먼저 띄운 뒤:
//   dotnet ../../LockstepKit.DedicatedServer/bin/Release/net10.0/LockstepKit.DedicatedServer.dll -port 7911 -logfile none -emptyexit 0 [-password secret]
//   dotnet bin/Release/net10.0/LockstepKit.GuardTest.dll 7911 idle|password|garbage   (password 모드는 서버를 -password secret 으로)
// idle = 입장 없이 버티기 · 같은 주소 6접속 / password = 5회 틀림 잠금 · 거절 후 끊기 / garbage = 깨진 참가 요청 · 정상 입장 유지
class Client : INetEventListener
{
    public readonly string Name; public NetManager Nm; public NetPeer Peer;
    public bool Connected, Disconnected; public string DiscReason = ""; public double DiscAt = -1;
    public List<string> Responses = new List<string>();
    static readonly Stopwatch Clock = Stopwatch.StartNew();
    public static double Now => Clock.Elapsed.TotalSeconds;
    public Client(string name) { Name = name; Nm = new NetManager(this) { DisconnectTimeout = 10000 }; Nm.Start(); }
    public void Connect(int port) => Peer = Nm.Connect("127.0.0.1", port, "LockstepKit");
    public void Join(string password, string name = "tester")
    {
        var w = new NetDataWriter();
        MessageSerializer.WriteMessage(w, MessageType.JoinRequest, new JoinRequestMessage
        { PlayerName = name, Version = "dev", Password = password, ProtocolVersion = NetworkConst.ProtocolVersion });
        Peer.Send(w, DeliveryMethod.ReliableOrdered);
    }
    public void Garbage() { var w = new NetDataWriter(); MessageSerializer.WriteMessageType(w, MessageType.JoinRequest); w.Put(9999); w.Put((byte)7); Peer.Send(w, DeliveryMethod.ReliableOrdered); }
    public void OnPeerConnected(NetPeer p) { Connected = true; }
    public void OnPeerDisconnected(NetPeer p, DisconnectInfo i) { Disconnected = true; DiscReason = i.Reason.ToString(); DiscAt = Now; }
    public void OnNetworkReceive(NetPeer p, NetPacketReader r, byte c, DeliveryMethod d)
    {
        var t = MessageSerializer.ReadMessageType(r);
        if (t == MessageType.JoinResponse)
        { var m = MessageSerializer.ReadData<JoinResponseMessage>(r); Responses.Add($"{(m.Accepted ? "OK" : "REJECT")} code={m.RejectCode} '{m.RejectReason}'"); }
    }
    public void OnNetworkError(System.Net.IPEndPoint e, System.Net.Sockets.SocketError s) { }
    public void OnNetworkReceiveUnconnected(System.Net.IPEndPoint e, NetPacketReader r, UnconnectedMessageType t) { }
    public void OnNetworkLatencyUpdate(NetPeer p, int l) { }
    public void OnConnectionRequest(ConnectionRequest r) => r.Reject();
    public void OnMessageDelivered(NetPeer p, object u) { }
}

static class Program
{
    static List<Client> All = new List<Client>();
    static void Pump(double sec) { var end = Client.Now + sec; while (Client.Now < end) { foreach (var c in All) c.Nm.PollEvents(); Thread.Sleep(5); } }
    static Client New(string n, int port) { var c = new Client(n); All.Add(c); c.Connect(port); return c; }
    static int fails = 0;
    static void Check(bool ok, string what) { Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {what}"); if (!ok) fails++; }

    static int Main(string[] args)
    {
        int port = int.Parse(args[0]);
        string mode = args[1];
        if (mode == "idle")
        {
            // ① 입장 요청 없이 버티기 → 10초 무렵 끊겨야 한다
            var c = New("idle", port); Pump(1); Check(c.Connected, "idle: 접속됨");
            double t0 = Client.Now; Pump(13);
            Check(c.Disconnected && c.DiscAt - t0 > 7 && c.DiscAt - t0 < 12.5, $"idle: 입장 없이 10초 → 서버가 끊음 (경과 {c.DiscAt - t0:0.0}s, {c.DiscReason})");
            // ② 같은 주소 입장 전 접속 6개 → 5번째부터 즉시 끊김
            var many = new List<Client>(); for (int i = 0; i < 6; i++) many.Add(New("p" + i, port));
            Pump(2);
            int cut = 0; foreach (var m in many) if (m.Disconnected) cut++;
            Check(cut == 2, $"pending: 같은 주소 입장 전 접속 6개 중 상한(4) 초과 {cut}개 즉시 끊김 (기대 2)");
        }
        else if (mode == "password")
        {
            // ③ 비밀번호 틀림 5회 → 6번째는 맞는 비번이어도 잠금 거절 · 거절 후 서버가 끊음
            for (int i = 1; i <= 5; i++)
            {
                var c = New("w" + i, port); Pump(0.5); c.Join("wrong"); Pump(0.5);
                Check(c.Responses.Count == 1 && c.Responses[0].Contains("code=2"), $"password: {i}번째 틀림 → {string.Join(",", c.Responses)}");
                if (i == 1)
                {
                    // 정상 클라처럼 스스로 끊지 않고 버티면 3초 뒤 서버가 끊는다
                    Pump(4); Check(c.Disconnected, $"password: 거절 후 버틴 접속을 서버가 끊음 ({c.DiscReason})");
                }
                else c.Nm.DisconnectAll();
            }
            var right = New("right", port); Pump(0.5); right.Join("secret"); Pump(0.5);
            Check(right.Responses.Count == 1 && right.Responses[0].StartsWith("REJECT") && right.Responses[0].Contains("횟수 초과"),
                $"password: 잠금 중엔 맞는 비번도 거절 → {string.Join(",", right.Responses)}");
        }
        else if (mode == "garbage")
        {
            // ④ 입장 전 쓰레기 패킷 20개 → 오류 로그 5개 뒤 끊김
            var g = New("g", port); Pump(0.5);
            for (int i = 0; i < 20; i++) g.Garbage();
            Pump(2); Check(g.Disconnected, $"garbage: 입장 전 오류 반복 → 서버가 끊음 ({g.DiscReason})");
            // ⑤ 정상 입장은 그대로 된다 · 입장 뒤 쓰레기는 끊기지 않고 로그만 생략
            var ok = New("ok", port); Pump(0.5); ok.Join("", "normal"); Pump(0.5);
            Check(ok.Responses.Count == 1 && ok.Responses[0].StartsWith("OK"), $"normal: 정상 입장 → {string.Join(",", ok.Responses)}");
            for (int i = 0; i < 20; i++) ok.Garbage();
            Pump(12);
            Check(!ok.Disconnected, "normal: 입장한 사람은 쓰레기 패킷·10초 경과에도 끊기지 않음");
        }
        foreach (var c in All) c.Nm.Stop();
        Console.WriteLine(fails == 0 ? "ALL PASS" : $"FAIL {fails}");
        return fails;
    }
}
