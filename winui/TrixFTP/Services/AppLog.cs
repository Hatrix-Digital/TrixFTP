using TrixFTP.Models;

namespace TrixFTP.Services;

/// <summary>Application-wide log sink. UI subscribes and appends lines.</summary>
public static class AppLog
{
    public static event Action<LogEntry>? Line;

    public static void Write(string level, string msg)
    {
        Line?.Invoke(new LogEntry
        {
            Level = level,
            Text = $"[{DateTime.Now:HH:mm:ss}] {msg}"
        });
    }

    public static void Info(string msg) => Write("info", msg);
    public static void Warn(string msg) => Write("warn", msg);
    public static void Error(string msg) => Write("error", msg);
    public static void Out(string msg) => Write("out", msg);
    public static void In(string msg) => Write("in", msg);
}
