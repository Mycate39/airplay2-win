using System.Net;
using System.Net.Sockets;
using AirPlay2Win.Core.Logging;

namespace AirPlay2Win.Core.Rtsp;

/// <summary>Contexte d'une connexion de contrôle (une par émetteur, parfois plusieurs).</summary>
public sealed class RtspConnection
{
    private static int _nextId;

    public int Id { get; } = Interlocked.Increment(ref _nextId);
    public required IPEndPoint Remote { get; init; }
    public required IPEndPoint Local { get; init; }

    /// <summary>Nom de l'émetteur, s'il l'a donné (en-tête X-Apple-Client-Name ou SETUP).</summary>
    public string? ClientName { get; set; }

    /// <summary>État propre au protocole AirPlay (appairage, session…), rempli par le récepteur.</summary>
    public Dictionary<string, object> State { get; } = new();

    public string Tag => $"rtsp#{Id}";
}

public delegate Task<RtspResponse> RtspHandler(RtspConnection connection, RtspRequest request);

/// <summary>Serveur TCP (IPv4 + IPv6) qui lit les requêtes et délègue au <see cref="RtspHandler"/>.</summary>
public sealed class RtspServer : IAsyncDisposable
{
    private readonly int _port;
    private readonly RtspHandler _handler;
    private readonly string _serverHeader;
    private readonly CancellationTokenSource _cts = new();
    private TcpListener? _listener;
    private Task? _acceptLoop;

    public RtspServer(int port, RtspHandler handler, string serverHeader)
    {
        _port = port;
        _handler = handler;
        _serverHeader = serverHeader;
    }

    public void Start()
    {
        _listener = new TcpListener(IPAddress.IPv6Any, _port);
        _listener.Server.DualMode = true;
        try
        {
            _listener.Start();
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
        {
            throw new InvalidOperationException($"Le port TCP {_port} est déjà utilisé par une autre application.", ex);
        }
        Log.Info("rtsp", $"Serveur RTSP/HTTP en écoute sur le port TCP {_port}");
        _acceptLoop = AcceptLoopAsync(_cts.Token);
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener!.AcceptTcpClientAsync(ct); }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { Log.Error("rtsp", "Erreur d'acceptation", ex); continue; }
            _ = Task.Run(() => HandleClientAsync(client, ct), ct);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        client.NoDelay = true;
        var conn = new RtspConnection
        {
            Remote = Normalize((IPEndPoint)client.Client.RemoteEndPoint!),
            Local = Normalize((IPEndPoint)client.Client.LocalEndPoint!),
        };
        Log.Info(conn.Tag, $"Connexion de {conn.Remote} vers {conn.Local}");

        var parser = new RtspParser();
        var buffer = new byte[16 * 1024];
        try
        {
            await using var stream = client.GetStream();
            while (!ct.IsCancellationRequested)
            {
                var n = await stream.ReadAsync(buffer, ct);
                if (n == 0) break;
                parser.Feed(buffer.AsSpan(0, n));

                while (parser.TryParse() is { } request)
                {
                    var response = await DispatchAsync(conn, request);
                    await stream.WriteAsync(response.Serialize(request.Protocol), ct);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { /* fermeture côté iPhone */ }
        catch (Exception ex)
        {
            Log.Error(conn.Tag, "Connexion interrompue", ex);
        }
        finally
        {
            client.Dispose();
            Log.Info(conn.Tag, "Connexion fermée");
        }
    }

    private async Task<RtspResponse> DispatchAsync(RtspConnection conn, RtspRequest request)
    {
        Log.Debug(conn.Tag, $"← {request.Describe()}");
        RtspResponse response;
        try
        {
            response = await _handler(conn, request);
        }
        catch (Exception ex)
        {
            Log.Error(conn.Tag, $"Erreur en traitant {request}", ex);
            response = RtspResponse.WithStatus(500);
        }

        if (request.Header("CSeq") is { } cseq) response.Headers["CSeq"] = cseq;
        response.Headers["Server"] = _serverHeader;
        Log.Debug(conn.Tag, $"→ {response.Status} {RtspResponse.ReasonPhrase(response.Status)} ({response.Body.Length} octets)");
        return response;
    }

    private static IPEndPoint Normalize(IPEndPoint ep) =>
        ep.Address.IsIPv4MappedToIPv6 ? new IPEndPoint(ep.Address.MapToIPv4(), ep.Port) : ep;

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener?.Stop();
        if (_acceptLoop is not null)
        {
            try { await _acceptLoop; } catch { /* arrêt */ }
        }
        _cts.Dispose();
    }
}
