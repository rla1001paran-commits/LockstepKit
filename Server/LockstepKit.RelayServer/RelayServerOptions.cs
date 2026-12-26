using System;
using System.IO;
using LockstepKit.Protocol.Messages;

namespace LockstepKit.RelayServer
{
    /// <summary>단일 프로세스 멀티룸 중계서버 실행 옵션.</summary>
    public sealed class RelayServerOptions
    {
        public int UdpPort = NetworkConst.DefaultPort;
        public string HttpListen = "http://0.0.0.0:7700";
        public string PublicHost = "127.0.0.1";
        public int MaxRooms = 200;
        public int MaxPeers = 1000;
        public int EmptyExitSec = 60;
        public int NoJoinExitSec = 120;
        public int MaxLifetimeSec = 14400;
        public int TokenTtlSec = 120;
        public bool DevSeed;
        /// <summary>인증 모드: "dev"(사설망 전용 dev:&lt;id&gt;) 또는 "open"(앞단 게이트웨이/테스트용 임의 ID 허용).</summary>
        public string Auth = "dev";
        public string LogFile = "";

        public static RelayServerOptions Parse(string[] args)
        {
            var opt = new RelayServerOptions();
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "-devseed") { opt.DevSeed = true; continue; }
                if (i + 1 >= args.Length) break;
                string v = args[i + 1];

                if (a == "-udp" && int.TryParse(v, out int udp)) { opt.UdpPort = udp; i++; }
                else if (a == "-http") { opt.HttpListen = v; i++; }
                else if (a == "-host") { opt.PublicHost = v; i++; }
                else if (a == "-maxrooms" && int.TryParse(v, out int mr)) { opt.MaxRooms = Math.Max(1, mr); i++; }
                else if (a == "-maxpeers" && int.TryParse(v, out int mp)) { opt.MaxPeers = Math.Max(2, mp); i++; }
                else if (a == "-emptyexit" && int.TryParse(v, out int ee)) { opt.EmptyExitSec = Math.Max(0, ee); i++; }
                else if (a == "-nojoinexit" && int.TryParse(v, out int nj)) { opt.NoJoinExitSec = Math.Max(0, nj); i++; }
                else if (a == "-maxlifetime" && int.TryParse(v, out int ml)) { opt.MaxLifetimeSec = Math.Max(0, ml); i++; }
                else if (a == "-tokenttl" && int.TryParse(v, out int ttl)) { opt.TokenTtlSec = Math.Max(15, ttl); i++; }
                else if (a == "-auth") { opt.Auth = v.ToLowerInvariant(); i++; }
                else if (a == "-logfile") { opt.LogFile = v; i++; }
            }

            if (opt.UdpPort < 1 || opt.UdpPort > 65535)
                throw new ArgumentException($"잘못된 UDP 포트: {opt.UdpPort}");
            if (opt.Auth != "dev" && opt.Auth != "open")
                throw new ArgumentException($"지원하지 않는 -auth 모드: {opt.Auth} (dev | open)");
            return opt;
        }

        public string Describe() =>
            $"udp={UdpPort} http={HttpListen} publicHost={PublicHost} maxRooms={MaxRooms} maxPeers={MaxPeers} auth={Auth}" +
            (DevSeed ? " devseed=on" : "");
    }
}
