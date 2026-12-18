using System;

namespace LockstepKit.Protocol
{
    /// <summary>
    /// 빌드 식별자 — 버전 게이트 단일 소스.
    /// 배포 빌드("steam:&lt;buildId&gt;" 또는 앱 빌드 태그)는 정확 일치 비교, 로컬 개발("dev")끼리는 통과합니다.
    /// 표시·게이트 전용이며 시뮬레이션 분기에 절대 사용하지 않습니다.
    /// </summary>
    public static class BuildVersion
    {
        public const string Dev = "dev";
        private const string SteamPrefix = "steam:";

        public static int SteamBuildId { get; set; }
        public static bool IsSteamBuild => SteamBuildId != 0;
        public static string Current => IsSteamBuild ? SteamPrefix + SteamBuildId : Dev;
        public static string AppVersion { get; set; } = "0.1.0";
        public static string Display => "v" + AppVersion;

        public static bool IsCompatible(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
            return string.Equals(a, b, StringComparison.Ordinal);
        }

        public static string Describe(string version)
        {
            if (string.IsNullOrEmpty(version)) return "(없음)";
            if (version == Dev) return "개발 빌드";
            return version;
        }
    }
}
