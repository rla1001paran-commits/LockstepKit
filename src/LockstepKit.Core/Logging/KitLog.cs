using System;

namespace LockstepKit.Core
{
    public enum LogCategory
    {
        General,
        Transport,
        Network,
        Lockstep,
        Simulation,
        Replay,
        Server,
        Data,
    }

    public enum LogLevel
    {
        Info,
        Warning,
        Error,
    }

    /// <summary>
    /// 엔진 비의존 공용 로그 출구.
    /// 기본은 콘솔 출력이며, 상위 앱/엔진(Unity, Godot, 서버 등)에서 <see cref="Sink"/>를 꽂아 출력 경로를 바꿀 수 있습니다.
    /// 출력 전용이며 시뮬레이션 분기에 사용하지 않습니다.
    /// </summary>
    public static class KitLog
    {
        public static Action<LogCategory, LogLevel, string> Sink;
        public static bool SuppressDefaultConsole;

        public static void Info(LogCategory category, string message) => Write(category, LogLevel.Info, message);
        public static void Warning(LogCategory category, string message) => Write(category, LogLevel.Warning, message);
        public static void Error(LogCategory category, string message) => Write(category, LogLevel.Error, message);

        private static void Write(LogCategory category, LogLevel level, string message)
        {
            var sink = Sink;
            if (sink != null)
            {
                sink(category, level, message);
                return;
            }
            if (!SuppressDefaultConsole)
                Console.WriteLine($"[{level}][{category}] {message}");
        }
    }
}
