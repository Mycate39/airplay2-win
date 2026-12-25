using System.Globalization;
using AirPlay2Win.Core.Logging;

namespace AirPlay2Win.Core.Config;

/// <summary>
/// Dernier volume AirPlay reçu, conservé d'un lancement à l'autre (last-volume.txt).
/// iOS reprend le volume annoncé par l'enceinte (« initialVolume ») quand elle rejoint un groupe : repartir
/// d'une valeur fixe à chaque lancement déséquilibrait le volume du groupe.
/// </summary>
public sealed class LastVolume : IDisposable
{
    private readonly string _path;
    private readonly object _lock = new();
    private readonly Timer _timer;
    private double? _pending;

    public LastVolume(string? path = null)
    {
        _path = path ?? Path.Combine(AppPaths.DataDirectory, "last-volume.txt");
        _timer = new Timer(_ => Flush());
    }

    /// <summary>Volume enregistré (dB AirPlay, -30..0), ou null s'il est absent ou illisible.</summary>
    public double? Load()
    {
        try
        {
            return File.Exists(_path)
                   && double.TryParse(File.ReadAllText(_path), NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
                   && v is >= -30 and <= 0 ? v : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn("reglages", $"Dernier volume illisible : {ex.Message}");
            return null;
        }
    }

    /// <summary>Retient le volume ; écrit une seconde après le dernier changement. « Muet » (-144) n'est pas retenu.</summary>
    public void Set(double airplayDb)
    {
        if (airplayDb is not (>= -30 and <= 0)) return;
        lock (_lock)
        {
            _pending = airplayDb;
            _timer.Change(1000, Timeout.Infinite);
        }
    }

    public void Flush()
    {
        lock (_lock)
        {
            if (_pending is not { } v) return;
            _pending = null;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                File.WriteAllText(_path, v.ToString("R", CultureInfo.InvariantCulture));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn("reglages", $"Dernier volume non enregistré : {ex.Message}");
            }
        }
    }

    public void Dispose()
    {
        _timer.Dispose();
        Flush();
    }
}
