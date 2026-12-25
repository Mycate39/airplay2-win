using System.Runtime.InteropServices;
using AirPlay2Win.Core.Timing;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace AirPlay2Win.Core.Audio;

/// <summary>Écoute numérique (WASAPI loopback) de ce qu'une sortie est en train de jouer. N'utilise aucun micro.</summary>
public sealed class LoopbackRecorder : IDisposable
{
    private readonly MMDevice _device;
    private readonly AudioClient _client;
    private readonly AudioCaptureClient _capture;
    private readonly int _channels;

    public string DeviceName { get; }
    public TimedAudio Audio { get; }

    public LoopbackRecorder(string deviceId)
    {
        using var enumerator = new MMDeviceEnumerator();
        _device = enumerator.GetDevice(deviceId);
        DeviceName = _device.FriendlyName;
        _client = _device.AudioClient;
        var mix = _client.MixFormat;
        _channels = mix.Channels;
        var isFloat = mix.Encoding == WaveFormatEncoding.IeeeFloat
                      || mix is WaveFormatExtensible { SubFormat: var sub } && sub == NAudio.Dmo.AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT;
        if (!isFloat || mix.BitsPerSample != 32) throw new NotSupportedException($"Format de mixage inattendu : {mix}");
        Audio = new TimedAudio(mix.SampleRate);
        _client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.Loopback, 500 * 10_000, 0, mix, Guid.Empty);
        _capture = _client.AudioCaptureClient;
        _client.Start();
    }

    /// <summary>Récupère les paquets disponibles (à appeler plus souvent que toutes les 500 ms).</summary>
    public void Poll()
    {
        while (_capture.GetNextPacketSize() > 0)
        {
            var ptr = _capture.GetBuffer(out var frames, out var flags, out var position, out var qpc100ns);
            if (frames > 0 && (flags & (AudioClientBufferFlags.Silent | AudioClientBufferFlags.TimestampError)) == 0)
            {
                var samples = new float[frames * _channels];
                Marshal.Copy(ptr, samples, 0, samples.Length);
                Audio.Add(samples, _channels, position, MonotonicClock.Qpc100nsToNs((ulong)qpc100ns));
            }
            _capture.ReleaseBuffer(frames);
        }
    }

    public void Dispose()
    {
        try { _client.Stop(); } catch (COMException) { }
        _capture.Dispose();
        _client.Dispose();
        _device.Dispose();
    }
}
