using System.Runtime.InteropServices;
using AirPlay2Win.Core.Logging;
using AirPlay2Win.Core.Timing;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace AirPlay2Win.Core.Audio;

/// <summary>Source d'échantillons qui sait à quel instant local chaque bloc sera entendu.</summary>
public interface IScheduledSampleSource
{
    WaveFormat WaveFormat { get; }

    /// <param name="heardAtNs">instant local (ns, base QPC) où le premier échantillon du bloc sortira du haut-parleur.</param>
    void Render(float[] buffer, int frames, long heardAtNs);
}

/// <summary>
/// Sortie WASAPI en mode partagé, pilotée par événement, avec conversion de format par Windows
/// (AUTOCONVERTPCM). À chaque période on calcule l'instant où le prochain échantillon écrit sera
/// joué, grâce à IAudioClock::GetPosition (position audible + horodatage QPC) :
///   entendu(n) = qpc(position) + (n − position) / fréquence + latence supplémentaire réglable.
/// La latence supplémentaire couvre ce que Windows ne voit pas (HDMI, TV, ampli, Bluetooth).
/// </summary>
public sealed class WasapiRenderer : IAudioOutput
{
    private readonly string _tag;
    private readonly IScheduledSampleSource _source;
    private readonly OutputDelayMonitor? _delay;
    private readonly MMDevice _device;
    private readonly AudioClient _client;
    private readonly AudioRenderClient _render;
    private readonly AudioClockClient _clock;
    private readonly EventWaitHandle _event = new(false, EventResetMode.AutoReset);
    private readonly Thread _thread;
    private readonly int _bufferFrames;
    private readonly int _channels;
    private readonly int _sampleRate;
    private volatile bool _running = true;
    private volatile bool _failed;
    private long _framesWritten;

    /// <summary>Latence ajoutée après WASAPI (ms) : à calibrer à l'oreille pour HDMI/Bluetooth.</summary>
    public double ExtraLatencyMs { get; set; }

    public string DeviceName => _device.FriendlyName;

    public string DeviceId { get; }

    public bool Failed => _failed;

    /// <summary>
    /// Sortie choisie dans les réglages, ou sortie par défaut de Windows si elle n'est pas disponible
    /// (écran éteint, casque débranché) : mieux vaut jouer ailleurs que ne rien jouer.
    /// La sortie par défaut tient compte du réglage par application du Mélangeur de volume.
    /// </summary>
    public static string ResolveDeviceId(string? chosenId)
    {
        using var enumerator = new MMDeviceEnumerator();
        if (chosenId is { Length: > 0 })
        {
            try
            {
                using var chosen = enumerator.GetDevice(chosenId);
                if (chosen.State == DeviceState.Active) return chosen.ID;
            }
            catch (COMException) { } // périphérique inconnu de Windows
        }
        using var def = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        return def.ID;
    }

    public WasapiRenderer(string tag, IScheduledSampleSource source, string deviceId, double extraLatencyMs, OutputDelayMonitor? delay = null)
    {
        _tag = tag;
        _source = source;
        _delay = delay;
        ExtraLatencyMs = extraLatencyMs;
        _channels = source.WaveFormat.Channels;
        _sampleRate = source.WaveFormat.SampleRate;

        using var enumerator = new MMDeviceEnumerator();
        _device = enumerator.GetDevice(deviceId);
        DeviceId = deviceId;
        _client = _device.AudioClient;

        const long bufferDuration100ns = 40 * 10_000; // 40 ms
        _client.Initialize(AudioClientShareMode.Shared,
            AudioClientStreamFlags.EventCallback | AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultQuality,
            bufferDuration100ns, 0, source.WaveFormat, Guid.Empty);
        _client.SetEventHandle(_event.SafeWaitHandle.DangerousGetHandle());
        _bufferFrames = _client.BufferSize;
        _render = _client.AudioRenderClient;
        _clock = _client.AudioClockClient;
        _delay?.DeviceOpened(_device, _sampleRate);

        Log.Info(_tag, $"Sortie « {_device.FriendlyName} » : WASAPI partagé, flux {_sampleRate} Hz → moteur {_client.MixFormat.SampleRate} Hz, " +
                       $"tampon {_bufferFrames * 1000 / _sampleRate} ms, latence du flux {_client.StreamLatency / 10_000.0:F1} ms, " +
                       $"latence supplémentaire {ExtraLatencyMs:F0} ms" +
                       (_delay is { Enabled: true } ? $", retard automatique {_delay.DelayMs:F1} ms" : ""));

        _thread = new Thread(Loop) { IsBackground = true, Priority = ThreadPriority.Highest, Name = "wasapi-render" };
        _thread.Start();
    }

    private void Loop()
    {
        var task = 0;
        var mmcss = AvSetMmThreadCharacteristics("Pro Audio", ref task);
        var temp = new float[_bufferFrames * _channels];
        try
        {
            Fill(temp); // pré-remplissage avant Start
            _client.Start();
            while (_running)
            {
                // Sans événement depuis 200 ms, Fill() lève une exception si le périphérique a disparu.
                _event.WaitOne(200);
                if (!_running) break;
                Fill(temp);
            }
        }
        catch (Exception ex) when (_running)
        {
            Log.Warn(_tag, $"Sortie audio interrompue (périphérique débranché ?) : {ex.Message}");
            _failed = true;
        }
        finally
        {
            if (mmcss != IntPtr.Zero) AvRevertMmThreadCharacteristics(mmcss);
        }
    }

    private void Fill(float[] temp)
    {
        var frames = _bufferFrames - _client.CurrentPadding;
        if (frames <= 0) return;

        var declared = PredictHeardTimeNs(_framesWritten);
        _source.Render(temp, frames, declared + (long)((ExtraLatencyMs + (_delay?.DelayMs ?? 0)) * 1_000_000));
        _delay?.OnRendered(temp, frames, _channels, _framesWritten, declared);

        var ptr = _render.GetBuffer(frames);
        Marshal.Copy(temp, 0, ptr, frames * _channels);
        _render.ReleaseBuffer(frames, AudioClientBufferFlags.None);
        _framesWritten += frames;
    }

    /// <summary>Instant local (ns) où l'échantillon d'indice <paramref name="frameIndex"/> (depuis le début du flux) sera joué.</summary>
    private long PredictHeardTimeNs(long frameIndex)
    {
        if (!_clock.GetPosition(out var position, out var qpc100ns) || qpc100ns == 0)
            return MonotonicClock.NowNs + (long)((frameIndex - 0) * 1e9 / _sampleRate);
        var playedFrames = (double)position / _clock.Frequency * _sampleRate;
        return MonotonicClock.Qpc100nsToNs(qpc100ns) + (long)((frameIndex - playedFrames) * 1e9 / _sampleRate);
    }

    public void Dispose()
    {
        _running = false;
        _event.Set();
        _thread.Join(1000);
        try { _client.Stop(); } catch { }
        _clock.Dispose();
        _render.Dispose();
        _client.Dispose();
        _device.Dispose();
        _event.Dispose();
    }

    [DllImport("avrt.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr AvSetMmThreadCharacteristics(string taskName, ref int taskIndex);

    [DllImport("avrt.dll")]
    private static extern bool AvRevertMmThreadCharacteristics(IntPtr handle);
}
