using System.Collections.Concurrent;
using System.Text;

namespace AirPlay2Win.Core.Logging;

public enum LogLevel { Trace = 0, Debug = 1, Info = 2, Warn = 3, Error = 4 }

/// <summary>
/// Journal minimaliste : console + fichier quotidien dans %LOCALAPPDATA%\AirPlay2Win\logs.
/// Thread-safe ; l'écriture disque se fait sur un thread dédié pour ne pas bloquer le réseau/audio.
/// </summary>
public static class Log
{
    private static readonly BlockingCollection<string> Queue = new(new ConcurrentQueue<string>(), 10_000);
    private static readonly Thread Writer;
    private static StreamWriter? _file;

    public static LogLevel MinimumLevel { get; set; } = LogLevel.Debug;
    public static bool Console { get; set; } = true;
    public static string Directory { get; }

    /// <summary>Déclenché pour chaque ligne (utilisé par l'interface pour le journal de debug).</summary>
    public static event Action<LogLevel, string>? LineWritten;

    static Log()
    {
        Directory = Path.Combine(AppPaths.DataDirectory, "logs");
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            var path = Path.Combine(Directory, $"airplay2win-{DateTime.Now:yyyyMMdd}.log");
            _file = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false))
            {
                AutoFlush = true
            };
        }
        catch
        {
            _file = null; // pas de fichier : on garde la console
        }

        Writer = new Thread(WriteLoop) { IsBackground = true, Name = "log-writer" };
        Writer.Start();
    }

    public static void Trace(string tag, string message) => Write(LogLevel.Trace, tag, message);
    public static void Debug(string tag, string message) => Write(LogLevel.Debug, tag, message);
    public static void Info(string tag, string message) => Write(LogLevel.Info, tag, message);
    public static void Warn(string tag, string message) => Write(LogLevel.Warn, tag, message);
    public static void Error(string tag, string message, Exception? ex = null) =>
        Write(LogLevel.Error, tag, ex is null ? message : $"{message} : {ex.GetType().Name}: {ex.Message}");

    public static void Write(LogLevel level, string tag, string message)
    {
        if (level < MinimumLevel) return;
        var line = $"{DateTime.Now:HH:mm:ss.fff} {LevelText(level)} [{tag}] {message}";
        Queue.TryAdd(line);
        LineWritten?.Invoke(level, line);
    }

    /// <summary>Formate un tampon en hexadécimal (tronqué) pour les logs de protocole.</summary>
    public static string Hex(ReadOnlySpan<byte> data, int max = 64)
    {
        var shown = data.Length > max ? data[..max] : data;
        var hex = Convert.ToHexString(shown).ToLowerInvariant();
        return data.Length > max ? $"{hex}… ({data.Length} octets)" : $"{hex} ({data.Length} octets)";
    }

    public static void Flush()
    {
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (Queue.Count > 0 && DateTime.UtcNow < deadline) Thread.Sleep(10);
    }

    private static string LevelText(LogLevel l) => l switch
    {
        LogLevel.Trace => "TRC",
        LogLevel.Debug => "DBG",
        LogLevel.Info => "INF",
        LogLevel.Warn => "WRN",
        _ => "ERR",
    };

    private static void WriteLoop()
    {
        foreach (var line in Queue.GetConsumingEnumerable())
        {
            if (Console) System.Console.WriteLine(line);
            try { _file?.WriteLine(line); } catch { /* disque plein, etc. */ }
        }
    }
}
