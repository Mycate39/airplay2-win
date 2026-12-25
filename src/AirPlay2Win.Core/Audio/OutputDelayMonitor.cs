using System.Text.Json;
using AirPlay2Win.Core.Logging;
using AirPlay2Win.Core.Timing;
using NAudio.CoreAudioApi;

namespace AirPlay2Win.Core.Audio;

/// <summary>
/// Mesure le retard ajouté après une sortie virtuelle (VB-Cable + SpatialHub, Sonar…), que Windows ne déclare pas :
/// on compare le son envoyé à celui qui arrive sur les vraies sorties (écran, casque), écouté en numérique (loopback).
/// Ni micro ni signal de test ; le son écouté reste en mémoire quelques secondes et n'est jamais enregistré.
/// Sur une sortie matérielle, le retard mesurable est nul : rien n'est écouté.
/// Ce qui vient après Windows (traitement de l'écran, ampli) reste à régler à l'oreille.
/// </summary>
public sealed class OutputDelayMonitor : IDisposable
{
    private const double WindowSeconds = (double)DelayEstimator.GridLength / DelayEstimator.GridRate;
    private const double MinDelayMs = -50, MaxDelayMs = 800;
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Retry = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan Period = TimeSpan.FromSeconds(15);

    private readonly string _tag;
    private readonly string _storePath;
    private readonly object _lock = new();
    private readonly ManualResetEventSlim _stop = new(false);
    private readonly Thread _thread;
    private volatile bool _enabled;
    private volatile Route? _route;
    private string? _lastError;

    /// <summary>Une ouverture de sortie : tout ce qui est propre à ce flux.</summary>
    private sealed class Route(string deviceId, bool isVirtual, int sampleRate, double initialMs)
    {
        public string DeviceId { get; } = deviceId;
        public bool IsVirtual { get; } = isVirtual;
        public TimedAudio Sent { get; } = new(sampleRate) { MaxSeconds = WindowSeconds + 2 };
        public DelayTracker Tracker { get; } = new(initialMs);
        public string? Via;
        public double DelayMs = initialMs;
    }

    public OutputDelayMonitor(string tag, bool enabled, string? storePath = null)
    {
        _tag = tag;
        _enabled = enabled;
        _storePath = storePath ?? Path.Combine(AppPaths.DataDirectory, "output-delay.json");
        _thread = new Thread(Loop) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "output-delay" };
        _thread.Start();
    }

    public bool Enabled { get => _enabled; set => _enabled = value; }

    /// <summary>Retard à compenser maintenant (ms) ; 0 si le calage automatique est désactivé.</summary>
    public double DelayMs => _enabled && _route is { } r ? Volatile.Read(ref r.DelayMs) : 0;

    /// <summary>État lisible pour l'interface, null si désactivé.</summary>
    public string? Describe()
    {
        if (!_enabled || _route is not { } r) return null;
        if (!r.IsVirtual) return "sortie directe, rien à compenser";
        return r.Tracker.Confirmed ? $"{r.DelayMs:0} ms compensés{(r.Via is { } v ? $" (vers {v})" : "")}" : "mesure en cours…";
    }

    /// <summary>À appeler à chaque ouverture de sortie, avant de jouer.</summary>
    public void DeviceOpened(MMDevice device, int sampleRate)
    {
        var isVirtual = IsVirtual(device);
        _route = new Route(device.ID, isVirtual, sampleRate, isVirtual ? LoadStored(device.ID) : 0);
    }

    /// <summary>Son envoyé à la sortie, avec l'instant où Windows pense qu'il sera entendu (sans compensation).</summary>
    public void OnRendered(float[] buffer, int frames, int channels, long startFrame, long declaredHeardNs)
    {
        if (!_enabled || _route is not { IsVirtual: true } r) return;
        lock (_lock) r.Sent.Add(buffer.AsSpan(0, frames * channels), channels, startFrame, declaredHeardNs);
    }

    /// <summary>
    /// Pilote installé sans matériel (énumérateur ROOT) : câble ou mélangeur virtuel, qui relaie vers une autre sortie.
    /// </summary>
    internal static bool IsVirtual(MMDevice device)
    {
        try
        {
            var key = new PropertyKey(new Guid("b3f8fa53-0004-438e-9003-51a46e139bfc"), 2); // {1}.ROOT\MEDIA\0002
            return device.Properties.Contains(key) && device.Properties[key].Value is string path && IsVirtualPath(path);
        }
        catch (Exception) { return false; }
    }

    internal static bool IsVirtualPath(string path) => path.Contains(@".ROOT\", StringComparison.OrdinalIgnoreCase);

    private void Loop()
    {
        var wait = Settle;
        while (!_stop.Wait(wait))
        {
            wait = Settle;
            if (!_enabled || _route is not { IsVirtual: true } route) continue;
            try
            {
                var measured = Measure(route);
                if (_stop.IsSet || _route != route) continue;
                if (measured is var (result, via) && result.Confidence >= DelayTracker.MinConfidence)
                {
                    var before = route.Tracker.CurrentMs;
                    route.Via = via;
                    if (route.Tracker.Feed(result))
                    {
                        Volatile.Write(ref route.DelayMs, route.Tracker.CurrentMs);
                        Store(route.DeviceId, route.Tracker.CurrentMs);
                        Log.Info(_tag, $"Retard de la sortie mesuré : {route.Tracker.CurrentMs:F1} ms vers « {via} » (avant {before:F1} ms, netteté {result.Confidence:F0})");
                    }
                    else Log.Debug(_tag, $"Mesure du retard : {result.DelayMs:F1} ms vers « {via} » (netteté {result.Confidence:F0}, appliqué {before:F1} ms)");
                }
                wait = route.Tracker is { Confirmed: true, Pending: false } ? Period : Retry;
                _lastError = null;
            }
            catch (Exception ex)
            {
                if (ex.Message != _lastError) Log.Warn(_tag, $"Mesure du retard impossible : {ex.Message}");
                _lastError = ex.Message;
                wait = Period;
            }
        }
    }

    /// <summary>Écoute les vraies sorties pendant ~4,5 s et renvoie la correspondance la plus nette (null si silence).</summary>
    private (DelayEstimator.Result Result, string Via)? Measure(Route route)
    {
        var recorders = new List<LoopbackRecorder>();
        try
        {
            using (var enumerator = new MMDeviceEnumerator())
                foreach (var d in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
                    using (d)
                    {
                        if (IsVirtual(d)) continue;
                        try { recorders.Add(new LoopbackRecorder(d.ID)); }
                        catch (Exception ex) { Log.Debug(_tag, $"« {d.FriendlyName} » ne peut pas être écoutée : {ex.Message}"); }
                    }
            if (recorders.Count == 0) return null;

            var start = MonotonicClock.NowNs;
            var end = start + (long)((WindowSeconds + 0.4) * 1e9);
            while (MonotonicClock.NowNs < end)
            {
                if (_stop.Wait(50) || _route != route || !_enabled) return null;
                foreach (var r in recorders) r.Poll();
            }

            TimedAudio sent;
            lock (_lock) sent = route.Sent.Snapshot();
            var reference = sent.ToGrid(start, DelayEstimator.GridRate, DelayEstimator.GridLength);
            (DelayEstimator.Result Result, string Via)? best = null;
            foreach (var r in recorders)
            {
                var heard = r.Audio.ToGrid(start, DelayEstimator.GridRate, DelayEstimator.GridLength);
                if (DelayEstimator.Estimate(reference, heard, MinDelayMs, MaxDelayMs) is { } e
                    && (best is null || e.Confidence > best.Value.Result.Confidence))
                    best = (e, r.DeviceName);
            }
            return best;
        }
        finally
        {
            foreach (var r in recorders) r.Dispose();
        }
    }

    // ───────── dernière valeur connue par sortie : évite un saut au début de chaque lecture ─────────

    private Dictionary<string, double> ReadStore()
    {
        try
        {
            return File.Exists(_storePath)
                ? JsonSerializer.Deserialize<Dictionary<string, double>>(File.ReadAllText(_storePath)) ?? new()
                : new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    private double LoadStored(string deviceId) =>
        ReadStore().TryGetValue(deviceId, out var ms) && ms is >= MinDelayMs and <= MaxDelayMs ? ms : 0;

    private void Store(string deviceId, double ms)
    {
        try
        {
            var all = ReadStore();
            all[deviceId] = Math.Round(ms, 2);
            Directory.CreateDirectory(Path.GetDirectoryName(_storePath)!);
            File.WriteAllText(_storePath, JsonSerializer.Serialize(all));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn(_tag, $"Retard mesuré non enregistré : {ex.Message}");
        }
    }

    public void Dispose()
    {
        _stop.Set();
        _thread.Join(2000);
    }
}
