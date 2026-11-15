using AirPlay2Win.Core.Logging;

namespace AirPlay2Win.App;

/// <summary>Garde les dernières lignes du journal en mémoire pour la fenêtre de debug.</summary>
public sealed class LogBuffer
{
    public const int Capacity = 5000;
    private readonly object _lock = new();
    private readonly Queue<(LogLevel Level, string Line)> _lines = new();

    public event Action<LogLevel, string>? LineAdded;

    public void Attach() => Log.LineWritten += Add;

    private void Add(LogLevel level, string line)
    {
        lock (_lock)
        {
            _lines.Enqueue((level, line));
            while (_lines.Count > Capacity) _lines.Dequeue();
        }
        LineAdded?.Invoke(level, line);
    }

    public List<(LogLevel Level, string Line)> Snapshot()
    {
        lock (_lock) return _lines.ToList();
    }
}
