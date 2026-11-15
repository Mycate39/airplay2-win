using AirPlay2Win.Core.Logging;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace AirPlay2Win.Core.Audio;

/// <summary>
/// File de lecture ordonnée par horodatage RTP + sortie WASAPI.
///
/// Jalon 3 (single-room) : la lecture se cale sur l'horloge locale. On démarre quand assez d'audio
/// est en tampon (flux realtime) ou quand l'émetteur envoie rate=1 (flux buffered), puis on lit les
/// échantillons à la suite. Le calage sur l'horloge PTP du groupe viendra au jalon 4.
/// </summary>
public sealed class AudioPlayer : ISampleProvider, IDisposable
{
    private readonly object _lock = new();
    private readonly SortedDictionary<long, float[]> _frames = new();
    private readonly string _tag;
    private readonly int _channels;
    private readonly int _startThresholdFrames;
    private readonly bool _autoStart;
    private WasapiOut? _output;

    private long _lastExtended = -1;     // dernier horodatage RTP étendu reçu (gestion du rebouclage 32 bits)
    private long _playPosition = -1;     // horodatage RTP (étendu) du prochain échantillon à jouer
    private bool _playing;
    private float _gain = 1f;

    // statistiques
    private long _framesPlayed, _silenceFrames, _gapFrames, _lateDropped;
    private DateTime _lastStats = DateTime.UtcNow;

    public WaveFormat WaveFormat { get; }
    public int SampleRate => WaveFormat.SampleRate;

    /// <param name="autoStart">true : démarre seul quand le tampon atteint le seuil (flux realtime).</param>
    public AudioPlayer(string tag, int sampleRate, int channels, double startThresholdSeconds, bool autoStart)
    {
        _tag = tag;
        _channels = channels;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
        _startThresholdFrames = (int)(startThresholdSeconds * sampleRate);
        _autoStart = autoStart;
    }

    /// <summary>Ouvre la sortie WASAPI (mode partagé). deviceId null = périphérique par défaut.</summary>
    public void Open(string? deviceId)
    {
        using var enumerator = new MMDeviceEnumerator();
        var device = deviceId is { Length: > 0 }
            ? enumerator.GetDevice(deviceId)
            : enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        _output = new WasapiOut(device, AudioClientShareMode.Shared, useEventSync: true, latency: 50);
        _output.Init(this);
        _output.Play();
        Log.Info(_tag, $"Sortie audio : « {device.FriendlyName} » (WASAPI partagé, {WaveFormat.SampleRate} Hz, {_channels} canaux)");
    }

    /// <summary>
    /// Volume AirPlay (-30..0, -144 = muet) → gain linéaire. La position du curseur iOS est répartie
    /// sur <paramref name="rangeDb"/> dB d'atténuation : 30 dB par défaut (le volume AirPlay est déjà en dB).
    /// Une plage plus petite rend le son plus fort à mi-course ; 0 = volume AirPlay ignoré (toujours plein).
    /// </summary>
    public static float GainFromAirPlayVolume(double airplayDb, double rangeDb = DefaultVolumeRangeDb)
    {
        if (airplayDb < -30) return 0f; // -144 = muet
        if (rangeDb <= 0) return 1f;
        var db = Math.Clamp(airplayDb, -30, 0) / 30.0 * rangeDb;
        return (float)Math.Pow(10, db / 20.0);
    }

    public const double DefaultVolumeRangeDb = 30;

    public double VolumeRangeDb { get; set; } = DefaultVolumeRangeDb;

    public void SetVolume(double airplayDb)
    {
        lock (_lock) _gain = GainFromAirPlayVolume(airplayDb, VolumeRangeDb);
    }

    /// <summary>Étend un horodatage RTP 32 bits en 64 bits, en suivant les rebouclages.</summary>
    private long Extend(uint ts)
    {
        if (_lastExtended < 0) return _lastExtended = ts;
        var delta = (int)(ts - (uint)_lastExtended);
        var ext = _lastExtended + delta;
        if (delta > 0) _lastExtended = ext;
        return ext;
    }

    /// <summary>Ajoute des échantillons décodés (entrelacés) commençant à l'horodatage RTP donné.</summary>
    public void Enqueue(uint rtpTimestamp, float[] samples)
    {
        if (samples.Length == 0) return;
        lock (_lock)
        {
            var ts = Extend(rtpTimestamp);
            if (_playPosition >= 0 && ts + samples.Length / _channels <= _playPosition)
            {
                _lateDropped++;
                return;
            }
            _frames[ts] = samples;

            if (!_playing && _autoStart && BufferedFramesUnlocked() >= _startThresholdFrames)
            {
                _playPosition = _frames.Keys.First();
                _playing = true;
                Log.Info(_tag, $"Lecture démarrée (tampon {BufferedFramesUnlocked() * 1000 / SampleRate} ms)");
            }
        }
    }

    /// <summary>Flux buffered : démarre (ou reprend) la lecture à partir de l'horodatage RTP indiqué.</summary>
    public void StartAt(uint rtpTimestamp)
    {
        lock (_lock)
        {
            var ts = _lastExtended < 0 ? rtpTimestamp : Extend(rtpTimestamp);
            _playPosition = ts;
            DropBeforeUnlocked(ts);
            _playing = true;
            Log.Info(_tag, $"Lecture à partir de rtp={rtpTimestamp} (tampon {BufferedFramesUnlocked() * 1000 / SampleRate} ms)");
        }
    }

    public void Pause()
    {
        lock (_lock)
        {
            if (_playing) Log.Info(_tag, "Pause");
            _playing = false;
        }
    }

    /// <summary>Supprime tout l'audio jusqu'à l'horodatage indiqué (exclu).</summary>
    public void FlushUntil(uint rtpTimestamp)
    {
        lock (_lock)
        {
            var ts = _lastExtended < 0 ? rtpTimestamp : Extend(rtpTimestamp);
            var before = _frames.Count;
            DropBeforeUnlocked(ts);
            if (_playPosition >= 0 && _playPosition < ts) _playPosition = ts;
            Log.Info(_tag, $"Flush jusqu'à rtp={rtpTimestamp} : {before - _frames.Count} trames supprimées");
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _frames.Clear();
            _playing = false;
            _playPosition = -1;
            _lastExtended = -1;
            Log.Info(_tag, "Tampon audio vidé");
        }
    }

    /// <summary>Durée d'audio en attente (secondes), pour réguler la lecture du flux TCP.</summary>
    public double BufferedSeconds
    {
        get { lock (_lock) return BufferedFramesUnlocked() / (double)SampleRate; }
    }

    private long BufferedFramesUnlocked()
    {
        if (_frames.Count == 0) return 0;
        var first = _playPosition >= 0 ? Math.Max(_playPosition, _frames.Keys.First()) : _frames.Keys.First();
        var lastKey = _frames.Keys.Last();
        return Math.Max(0, lastKey + _frames[lastKey].Length / _channels - first);
    }

    private void DropBeforeUnlocked(long ts)
    {
        var drop = _frames.Where(kv => kv.Key + kv.Value.Length / _channels <= ts).Select(kv => kv.Key).ToList();
        foreach (var k in drop) _frames.Remove(k);
    }

    /// <summary>Appelé par WASAPI : remplit le tampon de sortie.</summary>
    public int Read(float[] buffer, int offset, int count)
    {
        lock (_lock)
        {
            var written = 0;
            while (written < count)
            {
                if (!_playing || _frames.Count == 0)
                {
                    // silence (pause ou sous-alimentation), sans avancer la position de lecture
                    Array.Clear(buffer, offset + written, count - written);
                    if (_playing) _silenceFrames += (count - written) / _channels;
                    written = count;
                    break;
                }

                var (key, frame) = _frames.First();
                var frameLen = frame.Length / _channels;
                if (key + frameLen <= _playPosition)
                {
                    _frames.Remove(key); // trame entièrement passée
                    continue;
                }
                if (key > _playPosition)
                {
                    // trou (paquet perdu) : silence jusqu'à la trame suivante
                    var gap = (int)Math.Min(key - _playPosition, (count - written) / _channels);
                    Array.Clear(buffer, offset + written, gap * _channels);
                    written += gap * _channels;
                    _playPosition += gap;
                    _gapFrames += gap;
                    continue;
                }

                var start = (int)(_playPosition - key);
                var n = Math.Min(frameLen - start, (count - written) / _channels);
                for (var i = 0; i < n * _channels; i++)
                    buffer[offset + written + i] = frame[start * _channels + i] * _gain;
                written += n * _channels;
                _playPosition += n;
                _framesPlayed += n;
                if (start + n >= frameLen) _frames.Remove(key);
            }

            if ((DateTime.UtcNow - _lastStats).TotalSeconds >= 10)
            {
                _lastStats = DateTime.UtcNow;
                Log.Debug(_tag, $"Lecture : joué {_framesPlayed * 1000 / SampleRate} ms, tampon {BufferedFramesUnlocked() * 1000 / SampleRate} ms, " +
                                $"silences {_silenceFrames * 1000 / SampleRate} ms, trous {_gapFrames * 1000 / SampleRate} ms, paquets en retard {_lateDropped}");
            }
            return count;
        }
    }

    public void Dispose()
    {
        try { _output?.Stop(); } catch { }
        _output?.Dispose();
        _output = null;
    }
}
