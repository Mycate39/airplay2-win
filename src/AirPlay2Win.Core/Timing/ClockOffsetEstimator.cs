namespace AirPlay2Win.Core.Timing;

/// <summary>
/// Estimation de l'écart entre l'horloge maître PTP et l'horloge locale, sans Delay_Req :
///   échantillon = heure maître à l'émission du Sync − heure locale à sa réception.
/// Le temps de transit rend toujours l'échantillon trop PETIT (il arrive « en retard »). Le meilleur
/// estimateur est donc le MAXIMUM sur une fenêtre glissante : c'est le paquet qui a le moins attendu.
/// La fenêtre est assez courte (3 s) pour que la dérive entre les deux horloges (≤ 100 ppm, soit
/// ≤ 0,3 ms sur la fenêtre) reste négligeable devant l'objectif de 20 ms.
/// La dérive est mesurée à part (régression sur l'historique), pour les journaux.
///
/// Approche décrite par le comportement de nqptp (filtre asymétrique) ; implémentation propre.
/// </summary>
public sealed class ClockOffsetEstimator
{
    private readonly long _windowNs;
    private readonly Queue<(long LocalNs, long OffsetNs)> _window = new();
    private readonly Queue<(long LocalNs, long OffsetNs)> _history = new(); // estimations, pour la dérive
    private long _lastHistoryNs;

    public int SampleCount { get; private set; }
    public long LastSampleLocalNs { get; private set; }
    public long? OffsetNs { get; private set; }

    /// <summary>Dispersion (max − min) des échantillons de la fenêtre : indicateur de gigue réseau.</summary>
    public long JitterNs { get; private set; }

    public ClockOffsetEstimator(TimeSpan? window = null)
    {
        _windowNs = (long)(window ?? TimeSpan.FromSeconds(3)).TotalMilliseconds * 1_000_000;
    }

    public void AddSample(long localNs, long offsetNs)
    {
        // Saut d'horloge du maître vers l'arrière (> 50 ms sous l'estimation) : on repart de zéro.
        if (OffsetNs is { } current && offsetNs < current - 50_000_000)
        {
            _stepCandidates++;
            if (_stepCandidates < 4) return; // peut-être un paquet très retardé
            _window.Clear();
            _history.Clear();
        }
        _stepCandidates = 0;

        _window.Enqueue((localNs, offsetNs));
        while (_window.Count > 0 && _window.Peek().LocalNs < localNs - _windowNs) _window.Dequeue();

        long max = long.MinValue, min = long.MaxValue;
        foreach (var (_, o) in _window)
        {
            if (o > max) max = o;
            if (o < min) min = o;
        }
        OffsetNs = max;
        JitterNs = max - min;
        SampleCount++;
        LastSampleLocalNs = localNs;

        if (localNs - _lastHistoryNs >= 1_000_000_000)
        {
            _lastHistoryNs = localNs;
            _history.Enqueue((localNs, max));
            while (_history.Count > 120) _history.Dequeue();
        }
    }

    private int _stepCandidates;

    /// <summary>Dérive maître/local en ppm (pente de l'offset), si l'historique est suffisant.</summary>
    public double? DriftPpm
    {
        get
        {
            if (_history.Count < 10) return null;
            var pts = _history.ToArray();
            double x0 = pts[0].LocalNs, y0 = pts[0].OffsetNs;
            double sx = 0, sy = 0, sxx = 0, sxy = 0;
            foreach (var (x, y) in pts)
            {
                double dx = x - x0, dy = y - y0;
                sx += dx; sy += dy; sxx += dx * dx; sxy += dx * dy;
            }
            var n = pts.Length;
            var denom = n * sxx - sx * sx;
            return denom == 0 ? null : (n * sxy - sx * sy) / denom * 1e6;
        }
    }

    public void Reset()
    {
        _window.Clear();
        _history.Clear();
        OffsetNs = null;
        SampleCount = 0;
    }
}
