using System.Collections.Concurrent;
using System.IO;
using System.Text;

namespace RavenHud;

internal static class AppLogger
{
    private const long MaxFileBytes = 1024 * 1024; // ~1 MB
    private const int MaxBackups = 2;
    private const int MaxRateLimitKeys = 256;

    private static readonly object FileSync = new();
    private static readonly ConcurrentDictionary<string, long> LastLogTicks = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, byte> LoggedOnce = new(StringComparer.Ordinal);

    public static string LogDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "RavenHud",
        "logs");

    public static string LogFilePath => Path.Combine(LogDirectory, "ravenhud.log");

    public static void Info(string message) => Write("INFO", message, null);
    public static void Warn(string message, Exception? ex = null) => Write("WARN", message, ex);
    public static void Error(string message, Exception? ex = null) => Write("ERROR", message, ex);
    public static void Fatal(string context, Exception? ex) => Write("FATAL", context, ex);

    public static void LogOnce(string key, string message, Exception? ex = null, string level = "WARN")
    {
        if (LoggedOnce.Count >= MaxRateLimitKeys)
            return;
        if (LoggedOnce.TryAdd(key, 1))
            Write(level, message, ex);
    }

    public static void LogRateLimited(string key, string message, Exception? ex = null, int minIntervalMs = 60_000, string level = "WARN")
    {
        long now = Environment.TickCount64;
        if (LastLogTicks.TryGetValue(key, out long prev) && now - prev < minIntervalMs)
            return;
        if (LastLogTicks.Count >= MaxRateLimitKeys && !LastLogTicks.ContainsKey(key))
            LastLogTicks.Clear();
        LastLogTicks[key] = now;
        Write(level, message, ex);
    }

    private static void Write(string level, string message, Exception? ex)
    {
        try
        {
            StringBuilder sb = new(256);
            sb.Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"));
            sb.Append(" [").Append(level).Append("] ");
            sb.Append("[T").Append(Environment.CurrentManagedThreadId).Append("] ");
            sb.Append(message);
            if (ex is not null)
                sb.Append(" | ").Append(ex.GetType().Name).Append(": ").Append(ex.Message);
            if (level is "ERROR" or "FATAL" && ex is not null && !string.IsNullOrWhiteSpace(ex.StackTrace))
                sb.AppendLine().Append(ex.StackTrace);
            sb.AppendLine();

            string line = sb.ToString();
            lock (FileSync)
            {
                Directory.CreateDirectory(LogDirectory);
                RotateIfNeeded();
                File.AppendAllText(LogFilePath, line, Encoding.UTF8);
            }
        }
        catch
        {
            // Logging must never crash the application.
        }
    }

    private static void RotateIfNeeded()
    {
        if (!File.Exists(LogFilePath))
            return;

        long len = new FileInfo(LogFilePath).Length;
        if (len < MaxFileBytes)
            return;

        for (int i = MaxBackups; i >= 1; i--)
        {
            string dst = $"{LogFilePath}.{i}";
            string src = i == 1 ? LogFilePath : $"{LogFilePath}.{i - 1}";
            if (!File.Exists(src))
                continue;
            try
            {
                File.Move(src, dst, overwrite: true);
            }
            catch
            {
                // Ignore rotation failures on locked backup files.
            }
        }
    }
}
