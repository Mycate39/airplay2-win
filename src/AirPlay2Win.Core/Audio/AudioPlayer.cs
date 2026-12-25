using System.Diagnostics;
using AirPlay2Win.Core.Logging;
using AirPlay2Win.Core.Timing;
using NAudio.Wave;

namespace AirPlay2Win.Core.Audio;

/// <summary>
/// File de lecture ordonnée par horodatage RTP, qui joue chaque échantillon à l'heure voulue.
///
/// Avec une ancre (rtpTime ↔ heure réseau PTP, venant de SETRATEANCHORTIME ou des paquets 0xd7)
/// et une horloge PTP valide, la position voulue à l'instant où le bloc sera entendu vaut :
///   rtp(t) = rtpAncre + (heureMaître(t) − heureAncre) × fréquence
/// On compare à la position réelle et on corrige :
///   • écart > 15 ms : recalage immédiat (on saute de l'audio, ou on attend en silence) ;
///   • écart > 0,5 ms : un échantillon supprimé ou répété par bloc (≈ 10 ms), inaudible,
///     ce qui compense la dérive de la carte son (jusqu'à ~2000 ppm).
/// Sans ancre ou sans horloge PTP, on retombe sur le comportement du jalon 3 (horloge locale).
/// </summary>
public sealed class AudioPlayer : IScheduledSampleSource, IDisposable
{
    private const double HardThresholdSeconds = 0.015;
    private const double WaitAnchorMaxSeconds = 1.5;
    private const double SettleSeconds = 0.3;
    private const double SettleThresholdSeconds = 0.002;
    private const double DeadBandSeconds = 0.0005;

    private readonly object _lock = new();
    private readonly record struct Frame(float[] Samples, int Sequence); // Sequence : 24 bits, -1 si inconnue
    private readonly SortedDictionary<long, Frame> _frames = new();
    private readonly List<(int? From, int Until)> _pendingFlushes = new();
    private readonly string _tag;
    private readonly int _channels;
    private readonly int _startThresholdFrames;
    private readonly bool _autoStart;
    private readonly PtpClock? _ptp;
    private OutputFollower? _output;
    private OutputDelayMonitor? _delay;

    private long _lastExtended = -1;
    private long _playPosition = -1;
    private bool _playing;
    private float _gain = 1f;
    private readonly float[] _lastFrame;

    // ancre PTP
    private bool _hasAnchor;
    private ulong _anchorClock;
    private long _anchorRtp;
    private long _anchorNetworkNs;
    private bool _synced;
    private int _settleFrames; // > 0 : trames restantes avant le recalage fin qui suit un changement de sortie
    private bool _warnedNoClock;

    // rattrapage : l'iPhone renvoie parfois le morceau depuis son début quand le PC rejoint la lecture
    private const int CatchUpMinPackets = 100;
    private int _lateRun;
    private long _lateRunStart, _lateRunRemaining;

    // statistiques
    private long _framesPlayed, _silenceFrames, _gapFrames, _lateDropped, _skipped, _repeated, _hardResyncs;
    private double _errSum, _errMin = double.MaxValue, _errMax = double.MinValue;
    private int _errCount;
    private DateTime _lastStats = DateTime.UtcNow;

    public WaveFormat WaveFormat { get; }
    public int SampleRate => WaveFormat.SampleRate;

    /// <summary>Dernier écart mesuré (ms, positif = en avance sur l'heure voulue).</summary>
    public double? LastSyncErrorMs { get; private set; }

    public AudioPlayer(string tag, int sampleRate, int channels, double startThresholdSeconds, bool autoStart, PtpClock? ptp = null)
    {
        _tag = tag;
        _channels = channels;
        _ptp = ptp;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
        _startThresholdFrames = (int)(startThresholdSeconds * sampleRate);
        _autoStart = autoStart;
        _lastFrame = new float[channels];
    }

    public void Open(string? deviceId, double extraLatencyMs, bool autoLatency = false)
    {
        _delay = new OutputDelayMonitor(_tag, autoLatency);
        if (deviceId is { Length: > 0 } && WasapiRenderer.ResolveDeviceId(deviceId) != deviceId)
            Log.Warn(_tag, "Sortie choisie indisponible : sortie par défaut utilisée");
        _output = new OutputFollower(_tag, () => WasapiRenderer.ResolveDeviceId(deviceId),
            (id, latency) => new WasapiRenderer(_tag, this, id, latency, _delay), Resync, extraLatencyMs);
        _output.StartWatching();
    }

    /// <summary>Changement de sortie : la position est recalculée sur l'horloge PTP au prochain bloc.</summary>
    internal void Resync()
    {
        lock (_lock)
        {
            _synced = false;
            _settleFrames = (int)(SettleSeconds * SampleRate);
        }
    }

    public double ExtraLatencyMs
    {
        get => _output?.ExtraLatencyMs ?? 0;
        set { if (_output is not null) _output.ExtraLatencyMs = value; }
    }

    /// <summary>Mesure et compense tout seul le retard des sorties virtuelles (en plus de <see cref="ExtraLatencyMs"/>).</summary>
    public bool AutoLatency
    {
        get => _delay?.Enabled ?? false;
        set { if (_delay is not null) _delay.Enabled = value; }
    }

    public string? AutoLatencyStatus => _delay?.Describe();

    // ───────────────────────────── volume ─────────────────────────────

    public const double DefaultVolumeRangeDb = 30;
    public double VolumeRangeDb { get; set; } = DefaultVolumeRangeDb;

    /// <summary>
    /// Volume AirPlay (-30..0, -144 = muet) → gain linéaire, réparti sur <paramref name="rangeDb"/> dB.
    /// 0 = volume AirPlay ignoré (toujours plein volume).
    /// </summary>
    public static float GainFromAirPlayVolume(double airplayDb, double rangeDb = DefaultVolumeRangeDb)
    {
        if (airplayDb < -30) return 0f;
        if (rangeDb <= 0) return 1f;
        var db = Math.Clamp(airplayDb, -30, 0) / 30.0 * rangeDb;
        return (float)Math.Pow(10, db / 20.0);
    }

    /// <summary>
    /// Volume local (0..3) réglé dans l'application, appliqué en plus du volume AirPlay.
    /// Au-delà de 1 (amplification), un limiteur doux évite la saturation.
    /// </summary>
    public float LocalGain { get; set; } = 1f;

    public const float MaxLocalGain = 3f;
    private const float LimiterKnee = 0.8f;

    /// <summary>
    /// Limiteur doux : linéaire jusqu'à ±0,8, puis courbe tanh qui tend vers ±1 sans jamais l'atteindre
    /// (pas d'écrêtage brutal quand l'amplification fait dépasser la pleine échelle).
    /// </summary>
    public static float SoftLimit(float x)
    {
        var a = Math.Abs(x);
        if (a <= LimiterKnee) return x;
        var y = LimiterKnee + (1 - LimiterKnee) * MathF.Tanh((a - LimiterKnee) / (1 - LimiterKnee));
        return x < 0 ? -y : y;
    }

    public void SetVolume(double airplayDb)
    {
        lock (_lock) _gain = GainFromAirPlayVolume(airplayDb, VolumeRangeDb) * LocalGain;
    }

    public bool IsPlaying { get { lock (_lock) return _playing; } }

    // ───────────────────────────── entrées ─────────────────────────────

    private long Extend(uint ts)
    {
        if (_lastExtended < 0) return _lastExtended = ts;
        var delta = (int)(ts - (uint)_lastExtended);
        var ext = _lastExtended + delta;
        if (delta > 0) _lastExtended = ext;
        return ext;
    }

    /// <summary>Étend sans faire avancer la référence (pour une ancre ou un flush).</summary>
    private long ExtendNear(uint ts) => _lastExtended < 0 ? ts : _lastExtended + (int)(ts - (uint)_lastExtended);

    /// <param name="sequence">Numéro de séquence sur 24 bits (flux buffered), pour appliquer les FLUSHBUFFERED ; -1 si inconnu.</param>
    public void Enqueue(uint rtpTimestamp, float[] samples, int sequence = -1)
    {
        if (samples.Length == 0) return;
        lock (_lock)
        {
            if (sequence >= 0 && _pendingFlushes.Count > 0)
            {
                // Les paquets arrivent dans l'ordre (TCP) : une demande est finie dès qu'on dépasse sa borne.
                _pendingFlushes.RemoveAll(f => SeqDiff(sequence, f.Until) >= 0);
                if (_pendingFlushes.Any(f => InFlush(sequence, f.From, f.Until))) return;
            }
            var ts = Extend(rtpTimestamp);
            if (_playPosition >= 0 && ts + samples.Length / _channels <= _playPosition)
            {
                _lateDropped++;
                if (_lateRun++ == 0) _lateRunStart = Stopwatch.GetTimestamp();
                _lateRunRemaining = _playPosition - ts;
                if (_lateRun == CatchUpMinPackets)
                    Log.Info(_tag, $"L'émetteur renvoie du son déjà passé ({_lateRunRemaining / SampleRate} s avant la position de lecture) : silence en attendant la suite");
                return;
            }
            if (_lateRun >= CatchUpMinPackets)
                Log.Info(_tag, $"Rattrapage terminé : {_lateRun} blocs déjà passés reçus en {Stopwatch.GetElapsedTime(_lateRunStart).TotalSeconds:F1} s");
            _lateRun = 0;
            _frames[ts] = new Frame(samples, sequence);

            // Avec PTP, on attend l'ancre avant de démarrer (sinon la lecture part sans synchro puis saute
            // quand l'ancre arrive) ; repli au bout de 1,5 s de tampon si elle ne vient jamais.
            var buffered = BufferedFramesUnlocked();
            var waitAnchor = _ptp is not null && !_hasAnchor && buffered < WaitAnchorMaxSeconds * SampleRate;
            if (!_playing && _autoStart && !waitAnchor && buffered >= _startThresholdFrames)
            {
                _playPosition = _frames.Keys.First();
                _playing = true;
                Log.Info(_tag, $"Lecture démarrée (tampon {BufferedFramesUnlocked() * 1000 / SampleRate} ms{(_hasAnchor ? ", calée sur PTP" : "")})");
            }
        }
    }

    /// <summary>Ancre de temps : l'échantillon <paramref name="rtpTimestamp"/> doit être entendu à <paramref name="networkTimeNs"/> (horloge <paramref name="clockId"/>).</summary>
    public void SetAnchor(ulong clockId, uint rtpTimestamp, long networkTimeNs)
    {
        lock (_lock)
        {
            var ext = ExtendNear(rtpTimestamp);
            var changed = !_hasAnchor || clockId != _anchorClock;
            if (_hasAnchor && !changed)
            {
                // Cohérence avec l'ancre précédente (dérive annoncée par l'émetteur), pour les journaux.
                var expectedNs = _anchorNetworkNs + (ext - _anchorRtp) * 1_000_000_000L / SampleRate;
                var diffMs = (networkTimeNs - expectedNs) / 1e6;
                if (Math.Abs(diffMs) > 1) Log.Debug(_tag, $"Nouvelle ancre décalée de {diffMs:F2} ms par rapport à la précédente");
            }
            _hasAnchor = true;
            _anchorClock = clockId;
            _anchorRtp = ext;
            _anchorNetworkNs = networkTimeNs;
            if (changed)
            {
                _synced = false;
                _warnedNoClock = false;
                Log.Info(_tag, $"Ancre : rtp={rtpTimestamp} ↔ {networkTimeNs / 1e9:F6} s sur l'horloge {clockId:X16}");
            }
        }
    }

    public void StartAt(uint rtpTimestamp)
    {
        lock (_lock)
        {
            var ts = ExtendNear(rtpTimestamp);
            _playPosition = ts;
            DropBeforeUnlocked(ts);
            _playing = true;
            _synced = false;
            Log.Info(_tag, $"Lecture à partir de rtp={rtpTimestamp} (tampon {BufferedFramesUnlocked() * 1000 / SampleRate} ms)");
        }
    }

    public void Pause()
    {
        lock (_lock)
        {
            if (_playing) Log.Info(_tag, "Pause");
            _playing = false;
            _synced = false;
        }
    }

    public void FlushUntil(uint rtpTimestamp)
    {
        lock (_lock)
        {
            var ts = ExtendNear(rtpTimestamp);
            var before = _frames.Count;
            DropBeforeUnlocked(ts);
            if (_playPosition >= 0 && _playPosition < ts) _playPosition = ts;
            _synced = false;
            Log.Info(_tag, $"Flush jusqu'à rtp={rtpTimestamp} : {before - _frames.Count} trames supprimées");
        }
    }

    /// <summary>Écart signé entre deux numéros de séquence de 24 bits.</summary>
    private static int SeqDiff(int a, int b) => ((a - b) << 8) >> 8;

    private static bool InFlush(int seq, int? from, int until) =>
        seq >= 0 && SeqDiff(seq, until) < 0 && (from is not { } f || SeqDiff(seq, f) >= 0);

    /// <summary>
    /// FLUSHBUFFERED : les paquets <paramref name="fromSequence"/> (compris) à <paramref name="untilSequence"/> (exclu)
    /// sont annulés, y compris ceux qui ne sont pas encore arrivés.
    /// Avec une borne de début, c'est un remplacement de la suite (file d'attente modifiée…) : on continue à jouer
    /// ce qui précède, et l'émetteur renvoie la nouvelle suite à partir de l'horodatage de début. Constaté le
    /// 25/12/2026 : le paquet untilSequence porte exactement l'horodatage flushFromTS.
    /// Sans borne de début, tout ce qui précède est annulé (saut, changement de morceau).
    /// </summary>
    public void FlushSequences(int? fromSequence, int untilSequence, uint untilTimestamp)
    {
        lock (_lock)
        {
            var drop = _frames.Where(kv => InFlush(kv.Value.Sequence, fromSequence, untilSequence)).Select(kv => kv.Key).ToList();
            foreach (var k in drop) _frames.Remove(k);
            _pendingFlushes.Add((fromSequence, untilSequence));
            if (fromSequence is null)
            {
                // En pause, la prochaine ancre dira où reprendre : d'ici là, ne pas juger « en retard » les
                // paquets du nouveau morceau, dont l'horodatage est sans rapport avec l'ancien.
                if (!_playing) _playPosition = -1;
                else if (ExtendNear(untilTimestamp) is var ts && _playPosition >= 0 && _playPosition < ts) _playPosition = ts;
                _synced = false;
                _lateRun = 0;
            }
            Log.Info(_tag, $"Flush {(fromSequence is null ? "complet" : "de la suite")} jusqu'au paquet {untilSequence} : {drop.Count} trames supprimées, " +
                           $"{BufferedFramesUnlocked() * 1000 / SampleRate} ms conservées");
        }
    }

    /// <summary>
    /// Vide le tampon (FLUSH). L'ancre est conservée : elle relie la timeline RTP à l'horloge du groupe
    /// et reste valable. L'iPhone envoie souvent FLUSH juste après SETRATEANCHORTIME au premier lancement ;
    /// perdre l'ancre faisait démarrer la lecture sans synchro puis sauter ~1 s plus tard (coupure audible).
    /// </summary>
    public void Clear()
    {
        lock (_lock)
        {
            _frames.Clear();
            _pendingFlushes.Clear();
            _playing = false;
            _playPosition = -1;
            _lateRun = 0;
            _lastExtended = _hasAnchor ? _anchorRtp : -1; // les prochains paquets s'étendent près de l'ancre
            _synced = false;
            Log.Info(_tag, "Tampon audio vidé");
        }
    }

    /// <summary>
    /// Secondes de musique déjà passée qu'il reste à recevoir avant que le son reprenne, ou null en temps normal.
    /// </summary>
    public double? CatchUpSeconds
    {
        get { lock (_lock) return _playing && _frames.Count == 0 && _lateRun >= CatchUpMinPackets ? _lateRunRemaining / (double)SampleRate : null; }
    }

    public double BufferedSeconds
    {
        get { lock (_lock) return BufferedFramesUnlocked() / (double)SampleRate; }
    }

    private long BufferedFramesUnlocked()
    {
        if (_frames.Count == 0) return 0;
        var first = _playPosition >= 0 ? Math.Max(_playPosition, _frames.Keys.First()) : _frames.Keys.First();
        var lastKey = _frames.Keys.Last();
        return Math.Max(0, lastKey + _frames[lastKey].Samples.Length / _channels - first);
    }

    private void DropBeforeUnlocked(long ts)
    {
        var drop = _frames.Where(kv => kv.Key + kv.Value.Samples.Length / _channels <= ts).Select(kv => kv.Key).ToList();
        foreach (var k in drop) _frames.Remove(k);
    }

    // ───────────────────────────── sortie ─────────────────────────────

    /// <summary>Sans contrainte d'heure (tests, ou sortie sans horloge).</summary>
    public int Read(float[] buffer, int offset, int count)
    {
        var tmp = offset == 0 ? buffer : new float[count];
        Render(tmp, count / _channels, heardAtNs: long.MinValue);
        if (offset != 0) Array.Copy(tmp, 0, buffer, offset, count);
        return count;
    }

    public void Render(float[] buffer, int frames, long heardAtNs)
    {
        lock (_lock)
        {
            var written = 0; // en trames
            var repeatOne = false;

            if (_playing && _hasAnchor && heardAtNs != long.MinValue)
            {
                if (_ptp is not null && _ptp.TryLocalToMaster(_anchorClock, heardAtNs, out var masterNs))
                {
                    var desired = _anchorRtp + (masterNs - _anchorNetworkNs) * (double)SampleRate / 1e9;
                    if (!_synced)
                    {
                        _playPosition = (long)Math.Round(desired);
                        _synced = true;
                        Log.Info(_tag, $"Lecture calée sur l'horloge PTP {_anchorClock:X16} (rtp {_playPosition})");
                    }
                    else if (_settleFrames > 0 && (_settleFrames -= frames) <= 0
                             && Math.Abs(_playPosition - desired) > SettleThresholdSeconds * SampleRate)
                    {
                        // La position d'une sortie qui vient de démarrer est imprécise (~10 ms) : une fois
                        // stable, on se recale d'un coup plutôt qu'en plusieurs secondes.
                        _playPosition = (long)Math.Round(desired);
                        _hardResyncs++;
                    }
                    var err = _playPosition - desired; // > 0 : en avance (on joue trop tôt)
                    TrackError(err);
                    var hard = HardThresholdSeconds * SampleRate;
                    var dead = DeadBandSeconds * SampleRate;
                    if (err > hard)
                    {
                        // trop tôt : silence pendant l'écart, sans avancer
                        var wait = (int)Math.Min(err, frames);
                        Array.Clear(buffer, 0, wait * _channels);
                        written = wait;
                        _hardResyncs++;
                    }
                    else if (err < -hard)
                    {
                        _playPosition = (long)Math.Round(desired); // trop tard : on saute
                        _hardResyncs++;
                    }
                    else if (err > dead) repeatOne = true;
                    else if (err < -dead) { _playPosition++; _skipped++; }
                }
                else if (!_warnedNoClock)
                {
                    _warnedNoClock = true;
                    LastSyncErrorMs = null;
                    Log.Warn(_tag, $"Horloge PTP {_anchorClock:X16} indisponible : lecture sur l'horloge locale. {_ptp?.DescribeClock(_anchorClock)}");
                }
            }

            FillFrames(buffer, written, frames, repeatOne);
            MaybeLogStats();
        }
    }

    private void FillFrames(float[] buffer, int written, int frames, bool repeatOne)
    {
        while (written < frames)
        {
            if (!_playing || _frames.Count == 0)
            {
                Array.Clear(buffer, written * _channels, (frames - written) * _channels);
                if (_playing)
                {
                    _silenceFrames += frames - written;
                    // Calé sur l'horloge du groupe, le temps continue de passer même sans son : la lecture
                    // reprend ainsi exactement au bon endroit.
                    if (_synced) _playPosition += frames - written;
                }
                return;
            }

            var (key, (frame, _)) = _frames.First();
            var frameLen = frame.Length / _channels;
            if (key + frameLen <= _playPosition)
            {
                _frames.Remove(key);
                continue;
            }
            if (key > _playPosition)
            {
                var gap = (int)Math.Min(key - _playPosition, frames - written);
                Array.Clear(buffer, written * _channels, gap * _channels);
                written += gap;
                _playPosition += gap;
                _gapFrames += gap;
                continue;
            }

            var start = (int)(_playPosition - key);
            if (repeatOne)
            {
                // insère une copie de l'échantillon courant sans avancer : retarde la lecture d'1 trame
                for (var c = 0; c < _channels; c++) buffer[written * _channels + c] = _gain > 1f ? SoftLimit(frame[start * _channels + c] * _gain) : frame[start * _channels + c] * _gain;
                written++;
                _repeated++;
                repeatOne = false;
                continue;
            }

            var n = Math.Min(frameLen - start, frames - written);
            if (_gain > 1f)
                for (var i = 0; i < n * _channels; i++)
                    buffer[written * _channels + i] = SoftLimit(frame[start * _channels + i] * _gain);
            else
                for (var i = 0; i < n * _channels; i++)
                    buffer[written * _channels + i] = frame[start * _channels + i] * _gain;
            written += n;
            _playPosition += n;
            _framesPlayed += n;
            if (start + n >= frameLen) _frames.Remove(key);
        }
    }

    private void TrackError(double errFrames)
    {
        var ms = errFrames * 1000.0 / SampleRate;
        LastSyncErrorMs = ms;
        _errSum += ms;
        _errCount++;
        if (ms < _errMin) _errMin = ms;
        if (ms > _errMax) _errMax = ms;
    }

    private void MaybeLogStats()
    {
        if ((DateTime.UtcNow - _lastStats).TotalSeconds < 10) return;
        _lastStats = DateTime.UtcNow;
        var sync = _errCount > 0
            ? $", écart PTP moyen {_errSum / _errCount:F2} ms [{_errMin:F2} ; {_errMax:F2}], corrections −{_skipped}/+{_repeated}, recalages {_hardResyncs}"
            : _hasAnchor ? ", ancre reçue mais pas d'horloge PTP" : ", pas d'ancre PTP";
        Log.Debug(_tag, $"Lecture : joué {_framesPlayed * 1000 / SampleRate} ms, tampon {BufferedFramesUnlocked() * 1000 / SampleRate} ms, " +
                        $"silences {_silenceFrames * 1000 / SampleRate} ms, trous {_gapFrames * 1000 / SampleRate} ms, en retard {_lateDropped}{sync}");
        _errSum = 0; _errCount = 0; _errMin = double.MaxValue; _errMax = double.MinValue;
        _skipped = 0; _repeated = 0; _hardResyncs = 0;
    }

    public void Dispose()
    {
        _output?.Dispose();
        _output = null;
        _delay?.Dispose();
        _delay = null;
    }
}
