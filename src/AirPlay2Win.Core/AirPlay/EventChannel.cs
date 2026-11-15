using System.Net;
using System.Net.Sockets;
using AirPlay2Win.Core.Crypto;
using AirPlay2Win.Core.Logging;
using AirPlay2Win.Core.Network;
using AirPlay2Win.Core.Rtsp;

namespace AirPlay2Win.Core.AirPlay;

/// <summary>
/// Canal d'événements : après le premier SETUP, l'émetteur ouvre une connexion TCP vers notre
/// « eventPort ». Elle est chiffrée avec les clés « Events-* ». Shairport-sync se contente de la
/// lire. On fait pareil, en journalisant ce qui arrive.
/// </summary>
public sealed class EventChannel : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly HapCipher? _cipher;
    private readonly string _tag;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private TcpClient? _client;

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public EventChannel(PortAllocator ports, byte[]? sharedSecret, string tag)
    {
        _tag = tag;
        _listener = ports.ListenTcp("canal d'événements");
        _cipher = sharedSecret is null ? null : HapCipher.ForEventChannel(sharedSecret);
        _loop = RunAsync(_cts.Token);
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            _client = await _listener.AcceptTcpClientAsync(ct);
            Log.Info(_tag, $"Canal d'événements connecté depuis {_client.Client.RemoteEndPoint} (port {Port})");
            var stream = _client.GetStream();
            var parser = new RtspParser();
            var buffer = new byte[4096];
            while (!ct.IsCancellationRequested)
            {
                var n = await stream.ReadAsync(buffer, ct);
                if (n == 0) break;
                var plain = _cipher is null ? buffer[..n] : _cipher.Decrypt(buffer.AsSpan(0, n));
                parser.Feed(plain);
                while (parser.TryParse() is { } msg)
                    Log.Debug(_tag, $"Événement reçu : {msg.Describe()}");
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            Log.Warn(_tag, $"Canal d'événements interrompu : {ex.Message}");
        }
        finally
        {
            Log.Debug(_tag, "Canal d'événements fermé");
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _client?.Dispose();
        _listener.Stop();
        try { await _loop; } catch { /* arrêt */ }
        _cipher?.Dispose();
        _cts.Dispose();
    }
}
