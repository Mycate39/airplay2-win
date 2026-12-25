using AirPlay2Win.Core.Logging;

namespace AirPlay2Win.Core.Audio;

/// <summary>Sortie audio ouverte sur un périphérique donné.</summary>
public interface IAudioOutput : IDisposable
{
    string DeviceId { get; }

    /// <summary>Vrai si la sortie s'est arrêtée toute seule (périphérique débranché, format changé…).</summary>
    bool Failed { get; }

    double ExtraLatencyMs { get; set; }
}

/// <summary>
/// Garde la lecture sur la bonne sortie : relit environ une fois par seconde le périphérique à utiliser
/// (sortie choisie, sinon sortie par défaut de Windows pour ce processus) et rouvre la sortie s'il a changé
/// ou si elle est tombée. La source d'échantillons et l'émetteur ne voient qu'une courte interruption.
/// </summary>
public sealed class OutputFollower : IDisposable
{
    private static readonly TimeSpan Period = TimeSpan.FromSeconds(1);

    private readonly string _tag;
    private readonly Func<string> _resolve;
    private readonly Func<string, double, IAudioOutput> _open;
    private readonly Action _onSwitched;
    private readonly object _lock = new();
    private readonly ManualResetEventSlim _stop = new(false);
    private Thread? _thread;
    private IAudioOutput? _output;
    private double _extraLatencyMs;
    private bool _disposed;
    private string? _lastError;

    /// <param name="resolve">Identifiant du périphérique à utiliser maintenant (lève une exception s'il n'y en a aucun).</param>
    /// <param name="open">Ouvre la sortie sur ce périphérique, avec la latence supplémentaire en ms.</param>
    /// <param name="onSwitched">Appelé entre la fermeture de l'ancienne sortie et l'ouverture de la nouvelle.</param>
    public OutputFollower(string tag, Func<string> resolve, Func<string, double, IAudioOutput> open, Action onSwitched, double extraLatencyMs)
    {
        _tag = tag;
        _resolve = resolve;
        _open = open;
        _onSwitched = onSwitched;
        _extraLatencyMs = extraLatencyMs;
        _output = open(resolve(), extraLatencyMs);
    }

    public double ExtraLatencyMs
    {
        get { lock (_lock) return _extraLatencyMs; }
        set
        {
            lock (_lock)
            {
                _extraLatencyMs = value;
                if (_output is not null) _output.ExtraLatencyMs = value;
            }
        }
    }

    public void StartWatching()
    {
        _thread = new Thread(() => { while (!_stop.Wait(Period)) Check(); }) { IsBackground = true, Name = "audio-output-watch" };
        _thread.Start();
    }

    /// <summary>Une vérification : rouvre la sortie si nécessaire. En cas d'échec, réessaie à la vérification suivante.</summary>
    internal void Check()
    {
        lock (_lock)
        {
            if (_disposed) return;
            try
            {
                var wanted = _resolve();
                if (_output is { Failed: false } current && current.DeviceId == wanted) return;

                Log.Info(_tag, _output is { Failed: true } ? "Sortie audio perdue : réouverture" : "Sortie audio changée dans Windows : bascule");
                // L'ancienne sortie d'abord : deux sorties ne doivent jamais tirer sur la même source.
                _output?.Dispose();
                _output = null;
                _onSwitched();
                _output = _open(wanted, _extraLatencyMs);
                _lastError = null;
            }
            catch (Exception ex)
            {
                if (ex.Message != _lastError) Log.Warn(_tag, $"Sortie audio indisponible, nouvel essai chaque seconde : {ex.Message}");
                _lastError = ex.Message;
            }
        }
    }

    public void Dispose()
    {
        _stop.Set();
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _output?.Dispose();
            _output = null;
        }
        _thread?.Join(2000);
    }
}
