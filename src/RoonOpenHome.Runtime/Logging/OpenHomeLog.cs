using RoonOpenHome.Config;
using RoonDebug = Sooloos.Debug;

namespace RoonOpenHome.Logging;

internal static class OpenHomeLog
{
    private static readonly object FileLock = new();

    private enum Level
    {
        Debug = 0,
        Trace = 1,
        Info = 2,
        Warn = 3,
        Error = 4
    }

    private static Level ConfiguredLevel => OpenHomeConfig.Current.LogLevel switch
    {
        "debug" => Level.Debug,
        "trace" => Level.Trace,
        "warn" or "warning" => Level.Warn,
        "error" => Level.Error,
        _ => Level.Info
    };

    public static void Debug(string message) => Write(Level.Debug, message);
    public static void Trace(string message) => Write(Level.Trace, message);
    public static void Info(string message) => Write(Level.Info, message);
    public static void Warn(string message) => Write(Level.Warn, message);
    public static void Error(string message) => Write(Level.Error, message);

    public static void Error(string message, Exception ex)
    {
        Write(Level.Error, $"{message}: {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
    }

    private static void Write(Level level, string message)
    {
        if (level < ConfiguredLevel)
        {
            return;
        }

        string formatted = $"[openhome] {message}";
        try
        {
            switch (level)
            {
                case Level.Debug:
                    RoonDebug.WriteDebug("{0}", formatted);
                    break;
                case Level.Trace:
                    RoonDebug.WriteTrace("{0}", formatted);
                    break;
                case Level.Info:
                    RoonDebug.WriteInfo("{0}", formatted);
                    break;
                case Level.Warn:
                    RoonDebug.WriteWarning("{0}", formatted);
                    break;
                case Level.Error:
                    RoonDebug.WriteError("{0}", formatted);
                    break;
            }
        }
        catch
        {
            // Base.Debug may not yet be initialized very early in startup.
        }

        string logFile = OpenHomeConfig.Current.LogFile;
        if (!string.IsNullOrWhiteSpace(logFile))
        {
            try
            {
                string line = $"{DateTime.UtcNow:O} [{level.ToString().ToUpperInvariant()}] {formatted}{Environment.NewLine}";
                lock (FileLock)
                {
                    string? dir = Path.GetDirectoryName(logFile);
                    if (!string.IsNullOrWhiteSpace(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }
                    File.AppendAllText(logFile, line);
                }
            }
            catch
            {
                // Never break audio transport due to auxiliary log file write failure.
            }
        }
    }
}
