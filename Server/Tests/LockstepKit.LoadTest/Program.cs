// [H3-DSe] 데디 서버 부하 시험 (2026-11-25) — 합성 클라 N개로 '사람 N명 판'의 서버 CPU · 메모리 · 대역폭을 잰다.
//   dotnet build -c Release   (서버를 먼저 Release 빌드)
//   dotnet bin/Release/net10.0/LockstepKit.LoadTest.dll ../../LockstepKit.DedicatedServer/bin/Release/net10.0/LockstepKit.DedicatedServer.dll <접속수> <초> [배속=1] [초당명령=2.5] [포트=7870] [출력폴더]
//
// 하는 일: 서버를 띄우고 → N명 입장(맵 자리 8 을 넘는 접속은 서버가 관전으로 받는다) → 방장 아닌 사람 준비 → 방장이 게임 시작 요청 →
//          전원이 매 틱(초당 20 × 배속) 틱 입력 + 상태 해시를 보낸다(진짜 클라와 같은 메시지 · 같은 전송 방식).
//          틱 입력에는 초당 '초당명령' 개꼴로 32바이트 명령을 싣는다(APM 150 ≈ 2.5). 관전자도 진짜 클라처럼 빈 입력을 보낸다.
// 결과: 서버 로그의 '[Server] 자원' 줄(게임 중)을 평균해 한 줄로 낸다 + 클라 1명이 받은 양.
//
// 한계: 합성 클라 N개가 같은 장비 · 같은 프로세스에서 돈다(서버 CPU 는 서버 프로세스만 따로 잰다). 게임을 계산하지 않으므로 입력 내용은 가짜다.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Threading;
using LiteNetLib;
using LiteNetLib.Utils;
using LockstepKit.Protocol;
using LockstepKit.Protocol.Messages;

class LoadClient : INetEventListener
{
    public NetManager Nm; public NetPeer Peer;
    public int PlayerId = -1; public bool Rejected; public bool GameStarted;
    public long BytesReceived;
    public LoadClient() { Nm = new NetManager(this) { DisconnectTimeout = 10000 }; Nm.Start(); }
    public void Connect(int port) => Peer = Nm.Connect("127.0.0.1", port, "LockstepKit");

    public void Send<T>(MessageType type, T msg)
    {
        var w = new NetDataWriter();
        MessageSerializer.WriteMessage(w, type, msg);
        Peer.Send(w, DeliveryMethod.ReliableOrdered);
    }

    // 받은 틱 입력 · 해시 — 보낸 사람별 마지막 틱(순서 확인)과 개수. 묶음(RelayBundle)이면 풀어서 센다
    public long TickInputs, Hashes, OutOfOrder, Bundles;
    readonly Dictionary<int, int> _lastTickFrom = new Dictionary<int, int>();
    readonly NetDataReader _item = new NetDataReader();

    void Count(NetDataReader r, MessageType t)
    {
        if (t != MessageType.TickInput && t != MessageType.StateHash) return;
        int tick, pid;
        if (t == MessageType.TickInput) { var m = MessageSerializer.ReadData<TickInputMessage>(r); tick = m.Tick; pid = m.PlayerId; TickInputs++; }
        else { var m = MessageSerializer.ReadData<StateHashMessage>(r); tick = m.Tick; pid = m.PlayerId; Hashes++; return; }
        if (_lastTickFrom.TryGetValue(pid, out int last) && tick != last + 1) OutOfOrder++;
        _lastTickFrom[pid] = tick;
    }

    public void OnNetworkReceive(NetPeer p, NetPacketReader r, byte c, DeliveryMethod d)
    {
        BytesReceived += r.AvailableBytes;
        var t = MessageSerializer.ReadMessageType(r);
        if (t == MessageType.RelayBundle)
        {
            Bundles++;
            int count = r.GetUShort();
            for (int i = 0; i < count; i++)
            {
                int len = r.GetUShort();
                int start = r.Position;
                _item.SetSource(r.RawData, start, start + len);
                Count(_item, MessageSerializer.ReadMessageType(_item));
                r.SkipBytes(len);
            }
            return;
        }
        Count(r, t);
        if (t == MessageType.JoinResponse)
        {
            var m = MessageSerializer.ReadData<JoinResponseMessage>(r);
            if (m.Accepted) PlayerId = m.PlayerId; else Rejected = true;
        }
        else if (t == MessageType.GameStart) GameStarted = true;
    }
    public void OnPeerConnected(NetPeer p) { }
    public void OnPeerDisconnected(NetPeer p, DisconnectInfo i) { }
    public void OnNetworkError(System.Net.IPEndPoint e, SocketError s) { }
    public void OnNetworkReceiveUnconnected(System.Net.IPEndPoint e, NetPacketReader r, UnconnectedMessageType t) { }
    public void OnNetworkLatencyUpdate(NetPeer p, int l) { }
    public void OnConnectionRequest(ConnectionRequest r) => r.Reject();
    public void OnMessageDelivered(NetPeer p, object u) { }
}

static class Program
{
    const int MapSlots = 8;   // 서버 기본 맵 자리 — 이 수를 넘는 접속은 관전

    static List<LoadClient> All = new List<LoadClient>();
    static void Pump(double sec) { var sw = Stopwatch.StartNew(); while (sw.Elapsed.TotalSeconds < sec) { foreach (var c in All) c.Nm.PollEvents(); Thread.Sleep(2); } }

    static int Main(string[] args)
    {
        string serverDll = Path.GetFullPath(args[0]);
        int n = int.Parse(args[1]);
        int seconds = int.Parse(args[2]);
        int speed = args.Length > 3 ? int.Parse(args[3]) : 1;
        double cmdPerSec = args.Length > 4 ? double.Parse(args[4], CultureInfo.InvariantCulture) : 2.5;
        int port = args.Length > 5 ? int.Parse(args[5]) : 7870;
        string outDir = args.Length > 6 ? args[6] : Path.Combine(Path.GetTempPath(), "loadtest");
        Directory.CreateDirectory(outDir);
        string log = Path.Combine(outDir, $"server_n{n}_x{speed}_c{cmdPerSec.ToString(CultureInfo.InvariantCulture)}.log");
        if (File.Exists(log)) File.Delete(log);

        var psi = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { serverDll, "-port", port.ToString(), "-logfile", log, "-emptyexit", "0" }) psi.ArgumentList.Add(a);
        var server = Process.Start(psi);
        server.OutputDataReceived += (_, __) => { }; server.ErrorDataReceived += (_, __) => { };
        server.BeginOutputReadLine(); server.BeginErrorReadLine();
        Thread.Sleep(1500);

        try
        {
            // 입장 — 한 명씩(첫 입장자 = 방장)
            for (int i = 0; i < n; i++)
            {
                var c = new LoadClient(); All.Add(c);
                c.Connect(port); Pump(0.2);
                c.Send(MessageType.JoinRequest, new JoinRequestMessage
                { PlayerName = "L" + i, Version = "dev", Password = "", ProtocolVersion = NetworkConst.ProtocolVersion, JoinToken = null });
                Pump(0.2);
            }
            Pump(0.5);
            if (All.Any(c => c.PlayerId < 0)) { Console.WriteLine($"FAIL 입장 실패 {All.Count(c => c.PlayerId < 0)}명"); return 1; }

            for (int i = 1; i < n; i++) All[i].Send(MessageType.PlayerReady, new PlayerReadyMessage { PlayerId = All[i].PlayerId, IsReady = true });
            Pump(0.5);

            // 명부 = 관전 제외 플레이어(PlayerId 오름차순)
            var players = All.Take(Math.Min(n, MapSlots)).Select(c => c.PlayerId).OrderBy(x => x).ToArray();
            int k = players.Length;
            var start = new GameStartMessage
            {
                MapName = "Stage_8P", SpeedMultiplier = speed, RandomSeed = 1,
                RosterPlayerIds = players, RosterFactions = new int[k], RosterIsAI = new int[k], RosterAiDifficulty = new int[k],
                RosterTeamIds = Enumerable.Range(0, k).Select(x => x % 2).ToArray(), RosterColorIndices = Enumerable.Range(0, k).ToArray(),
            };
            All[0].Send(MessageType.StartGameRequest, new StartGameRequestMessage { Start = start });
            Pump(1.0);
            if (!All.All(c => c.GameStarted)) { Console.WriteLine($"FAIL 게임 시작 못 받음 {All.Count(c => !c.GameStarted)}명 (서버 로그 {log})"); return 1; }

            // 게임 — 매 틱 전원이 틱 입력 + 해시
            int tickRate = 20 * speed;
            var rng = new Random(7);
            var cmd = new byte[32]; rng.NextBytes(cmd);
            var empty = new byte[0];
            long recv0 = All[n - 1].BytesReceived;
            var sw = Stopwatch.StartNew();
            int tick = 0;
            while (sw.Elapsed.TotalSeconds < seconds)
            {
                int due = (int)(sw.Elapsed.TotalSeconds * tickRate);
                for (; tick < due; tick++)
                    foreach (var c in All)
                    {
                        bool hasCmd = rng.NextDouble() < cmdPerSec / tickRate;
                        c.Send(MessageType.TickInput, new TickInputMessage { Tick = tick, PlayerId = c.PlayerId, CommandData = hasCmd ? cmd : empty });
                        c.Send(MessageType.StateHash, new StateHashMessage { Tick = tick, PlayerId = c.PlayerId, Hash = 12345u });
                    }
                foreach (var c in All) c.Nm.PollEvents();
                Thread.Sleep(1);
            }
            double clientRecvKBs = (All[n - 1].BytesReceived - recv0) / sw.Elapsed.TotalSeconds / 1024.0;

            // 남은 것까지 받게 잠시 더 돌리고 — 클라마다 '다른 사람 수 × 틱' 만큼 받았는지, 보낸 사람별 틱이 1씩 이어졌는지 본다
            Pump(3.0);
            long expected = (long)(n - 1) * tick;
            long minInputs = All.Min(c => c.TickInputs), minHashes = All.Min(c => c.Hashes), outOfOrder = All.Sum(c => c.OutOfOrder);
            bool complete = minInputs == expected && minHashes == expected && outOfOrder == 0;
            Console.WriteLine($"{(complete ? "PASS" : "FAIL")} 전달 확인 — 클라마다 기대 {expected}개 · 받은 틱 입력 최소 {minInputs} · 해시 최소 {minHashes} · 순서 어긋남 {outOfOrder} · 묶음 {All[n - 1].Bundles}개(마지막 클라)");

            foreach (var c in All) c.Nm.DisconnectAll();
            Pump(1.0);
            server.WaitForExit(5000);

            // 서버 로그의 게임 중 '자원' 줄 평균 (처음 1줄은 시작 구간이라 뺀다)
            var rx = new Regex(@"자원 game=1 conn=(\d+) in=([\d.]+)KB/s out=([\d.]+)KB/s pin=(\d+)/s pout=(\d+)/s loss=(\d+) mem=([\d.]+)MB.*cpu=([\d.]+)%");
            var rows = File.ReadAllLines(log).Select(l => rx.Match(l)).Where(m => m.Success).Skip(1).ToList();
            double Avg(int g) => rows.Count == 0 ? 0 : rows.Average(m => double.Parse(m.Groups[g].Value, CultureInfo.InvariantCulture));
            double Max(int g) => rows.Count == 0 ? 0 : rows.Max(m => double.Parse(m.Groups[g].Value, CultureInfo.InvariantCulture));
            Console.WriteLine($"RESULT n={n} players={k} observers={n - k} x{speed} cmd/s={cmdPerSec} samples={rows.Count} " +
                              $"in={Avg(2):0.0}KB/s out={Avg(3):0.0}KB/s pin={Avg(4):0}/s pout={Avg(5):0}/s cpu={Avg(8):0.0}%(max {Max(8):0.0}) mem={Max(7):0.0}MB " +
                              $"client_recv={clientRecvKBs:0.0}KB/s ticks={tick}");
            Console.WriteLine("  " + (File.ReadAllLines(log).FirstOrDefault(l => l.Contains("자원 합계")) ?? "(합계 줄 없음)"));
            return 0;
        }
        finally
        {
            foreach (var c in All) c.Nm.Stop();
            try { if (!server.HasExited) server.Kill(); } catch { }
        }
    }
}
