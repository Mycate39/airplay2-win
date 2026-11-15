using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using AirPlay2Win.Core.Logging;
using AirPlay2Win.Core.Network;

namespace AirPlay2Win.Core.Audio;

/// <summary>Paramètres d'un flux tirés du SETUP n°2.</summary>
public sealed record StreamFormat(int Type, int CompressionType, long AudioFormat, int SampleRate, int SamplesPerFrame, int Channels = 2)
{
    public const int TypeRealtime = 96, TypeBuffered = 103;
    public const int CtAlac = 2, CtAac = 4, CtAacEld = 8, CtOpus = 32;

    public string Describe() =>
        $"{(Type == TypeRealtime ? "realtime (UDP)" : "buffered (TCP)")}, " +
        $"{CompressionType switch { CtAlac => "ALAC", CtAac => "AAC-LC", CtAacEld => "AAC-ELD", CtOpus => "Opus", _ => $"ct={CompressionType}" }}, " +
        $"{SampleRate} Hz, {SamplesPerFrame} échantillons/trame, audioFormat=0x{AudioFormat:X}";
}

/// <summary>Base commune : déchiffrement → décodage → lecture.</summary>
public abstract class AudioStream : IAsyncDisposable
{
    protected readonly string Tag;
    protected readonly StreamFormat Format;
    protected readonly AudioPacketDecryptor Decryptor;
    protected readonly MfAudioDecoder Decoder;
    protected readonly CancellationTokenSource Cts = new();
    protected long Received, DecryptFailures, DecodeFailures;
    private readonly UdpClient _control;
    private readonly Task _controlLoop;
    private int _controlLogged;

    public AudioPlayer Player { get; }
    public abstract int DataPort { get; }
    public int ControlPort => ((IPEndPoint)_control.Client.LocalEndPoint!).Port;

    protected AudioStream(string tag, StreamFormat format, byte[] shk, PortAllocator ports, string? deviceId, double volume, double volumeRangeDb, bool autoStart)
    {
        Tag = tag;
        Format = format;
        Decryptor = new AudioPacketDecryptor(shk);
        Decoder = format.CompressionType switch
        {
            StreamFormat.CtAlac => MfAudioDecoder.CreateAlac(MfAudioDecoder.AlacConfig(format.SamplesPerFrame, BitDepth(format), format.Channels, format.SampleRate)),
            StreamFormat.CtAac => MfAudioDecoder.CreateAac(MfAudioDecoder.AacLcConfig(format.SampleRate, format.Channels), format.SampleRate, format.Channels),
            _ => throw new NotSupportedException($"Compression non supportée : {format.Describe()}"),
        };
        Log.Info(tag, $"Décodeur : {Decoder.Description}");

        Player = new AudioPlayer(tag, format.SampleRate, format.Channels, startThresholdSeconds: 0.35, autoStart);
        Player.VolumeRangeDb = volumeRangeDb;
        Player.SetVolume(volume);
        Player.Open(deviceId);

        _control = ports.BindUdp("controlPort");
        _controlLoop = Task.Run(() => ControlLoopAsync(Cts.Token));
    }

    private static int BitDepth(StreamFormat f) => f.AudioFormat == 0x200000 ? 24 : 16; // ALAC/48k/24 bits

    /// <summary>Déchiffre, décode et met en file un paquet RTP audio complet.</summary>
    protected void HandlePacket(ReadOnlySpan<byte> packet)
    {
        Received++;
        if (Decryptor.Decrypt(packet) is not { } rtp)
        {
            if (DecryptFailures++ < 5)
                Log.Warn(Tag, $"Paquet audio indéchiffrable ({packet.Length} octets) : {Log.Hex(packet, 24)}");
            return;
        }

        if (Received <= 3 || Received % 2000 == 0)
            Log.Debug(Tag, $"Paquet n°{Received} : seq={rtp.Sequence} rtp={rtp.Timestamp} ssrc=0x{rtp.Ssrc:X8} pt={rtp.PayloadType} {rtp.Payload.Length} octets");

        float[] pcm;
        try
        {
            pcm = Decoder.Decode(rtp.Payload, Format.SamplesPerFrame);
        }
        catch (Exception ex)
        {
            if (DecodeFailures++ < 5) Log.Error(Tag, $"Décodage impossible (seq={rtp.Sequence})", ex);
            return;
        }
        Player.Enqueue(rtp.Timestamp, pcm);
    }

    /// <summary>Port de contrôle : demandes de retransmission, annonces de temps… Journalisé pour l'instant.</summary>
    private async Task ControlLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var r = await _control.ReceiveAsync(ct);
                if (_controlLogged++ < 10)
                    Log.Debug(Tag, $"Port de contrôle : paquet type 0x{(r.Buffer.Length > 1 ? r.Buffer[1] : 0):X2} de {r.RemoteEndPoint} : {Log.Hex(r.Buffer, 32)}");
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex) { Log.Warn(Tag, $"Port de contrôle interrompu : {ex.Message}"); }
    }

    public virtual async ValueTask DisposeAsync()
    {
        Cts.Cancel();
        _control.Dispose();
        try { await _controlLoop; } catch { }
        Player.Dispose();
        Decoder.Dispose();
        Decryptor.Dispose();
        Log.Info(Tag, $"Flux fermé : {Received} paquets reçus, {DecryptFailures} indéchiffrables, {DecodeFailures} non décodés");
    }
}

/// <summary>Flux realtime (type 96) : un paquet RTP par datagramme UDP.</summary>
public sealed class RealtimeAudioStream : AudioStream
{
    private readonly UdpClient _data;
    private readonly Task _loop;

    public override int DataPort => ((IPEndPoint)_data.Client.LocalEndPoint!).Port;

    public RealtimeAudioStream(string tag, StreamFormat format, byte[] shk, PortAllocator ports, string? deviceId, double volume, double volumeRangeDb)
        : base(tag, format, shk, ports, deviceId, volume, volumeRangeDb, autoStart: true)
    {
        _data = ports.BindUdp("dataPort realtime");
        _data.Client.ReceiveBufferSize = 1 << 20;
        _loop = Task.Run(() => LoopAsync(Cts.Token));
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var r = await _data.ReceiveAsync(ct);
                HandlePacket(r.Buffer);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex) { Log.Error(Tag, "Réception realtime interrompue", ex); }
    }

    public override async ValueTask DisposeAsync()
    {
        Cts.Cancel();
        _data.Dispose();
        try { await _loop; } catch { }
        await base.DisposeAsync();
    }
}

/// <summary>
/// Flux buffered (type 103) : connexion TCP, chaque paquet précédé de sa longueur
/// (uint16 big-endian, ces 2 octets compris). L'émetteur envoie en avance : on lit au plus
/// <see cref="MaxAheadSeconds"/> d'avance et le contrôle de flux TCP fait patienter l'iPhone.
/// </summary>
public sealed class BufferedAudioStream : AudioStream
{
    public const int AudioBufferSize = 8 * 1024 * 1024;
    private const double MaxAheadSeconds = 20;
    private readonly TcpListener _listener;
    private readonly Task _loop;
    private TcpClient? _client;

    public override int DataPort => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public BufferedAudioStream(string tag, StreamFormat format, byte[] shk, PortAllocator ports, string? deviceId, double volume, double volumeRangeDb)
        : base(tag, format, shk, ports, deviceId, volume, volumeRangeDb, autoStart: false)
    {
        _listener = ports.ListenTcp("dataPort buffered");
        _loop = Task.Run(() => LoopAsync(Cts.Token));
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        try
        {
            _client = await _listener.AcceptTcpClientAsync(ct);
            Log.Info(Tag, $"Flux buffered connecté depuis {_client.Client.RemoteEndPoint}");
            var stream = _client.GetStream();
            var lenBuf = new byte[2];
            var packet = new byte[64 * 1024];
            while (!ct.IsCancellationRequested)
            {
                await stream.ReadExactlyAsync(lenBuf, ct);
                var total = BinaryPrimitives.ReadUInt16BigEndian(lenBuf);
                if (total < 2) continue;
                var len = total - 2;
                await stream.ReadExactlyAsync(packet.AsMemory(0, len), ct);
                HandlePacket(packet.AsSpan(0, len));

                while (Player.BufferedSeconds > MaxAheadSeconds && !ct.IsCancellationRequested)
                    await Task.Delay(100, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (EndOfStreamException) { Log.Info(Tag, "Flux buffered fermé par l'émetteur"); }
        catch (IOException) { Log.Info(Tag, "Flux buffered interrompu"); }
        catch (ObjectDisposedException) { }
        catch (Exception ex) { Log.Error(Tag, "Réception buffered interrompue", ex); }
    }

    public override async ValueTask DisposeAsync()
    {
        Cts.Cancel();
        _client?.Dispose();
        _listener.Stop();
        try { await _loop; } catch { }
        await base.DisposeAsync();
    }
}
