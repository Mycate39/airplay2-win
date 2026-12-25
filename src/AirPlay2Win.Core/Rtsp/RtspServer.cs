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
    public object? Session { get; set; }

    /// <summary>Chiffrement actif sur cette connexion (après l'appairage).</summary>
    public Crypto.HapCipher? Cipher { get; internal set; }

    /// <summary>
    /// Chiffrement à activer juste APRÈS l'envoi de la réponse en cours
    /// (la réponse M4 de pair-setup part encore en clair).
    /// </summary>
    public Crypto.HapCipher? PendingCipher { get; set; }

    /// <summary>Vrai si l'émetteur a disparu sans fermer la connexion (Wi-Fi coupé…).</summary>
    public bool Lost { get; internal set; }

    /// <summary>Ressources liées à la connexion (canal d'événements…), libérées à sa fermeture.</summary>
    public List<IAsyncDisposable> Resources { get; } = new();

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
        EnableKeepAlive(client.Client);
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
                if (conn.Cipher is { } cipher)
                {
                    var plain = cipher.Decrypt(buffer.AsSpan(0, n));
                    Log.Trace(conn.Tag, $"{n} octets chiffrés reçus → {plain.Length} octets en clair");
                    parser.Feed(plain);
                }
                else
                {
                    parser.Feed(buffer.AsSpan(0, n));
                }

                while (parser.TryParse() is { } request)
                {
                    var response = await DispatchAsync(conn, request);
                    var bytes = response.Serialize(request.Protocol);
                    if (conn.Cipher is { } c) bytes = c.Encrypt(bytes);
                    await stream.WriteAsync(bytes, ct);

                    if (conn.PendingCipher is { } next)
                    {
                        conn.Cipher?.Dispose();
                        conn.Cipher = next;
                        conn.PendingCipher = null;
                        Log.Info(conn.Tag, "Canal RTSP chiffré activé (ChaCha20-Poly1305)");
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException ex)
        {
            conn.Lost = true;
            Log.Warn(conn.Tag, $"Émetteur perdu sans fermeture propre : {(ex.InnerException as SocketException)?.SocketErrorCode.ToString() ?? ex.Message}");
        }
        catch (System.Security.Cryptography.CryptographicException ex)
        {
            Log.Error(conn.Tag, "Déchiffrement impossible (clé ou compteur faux ?)", ex);
        }
        catch (Exception ex)
        {
            Log.Error(conn.Tag, "Connexion interrompue", ex);
        }
        finally
        {
            foreach (var r in conn.Resources)
            {
                try { await r.DisposeAsync(); } catch (Exception ex) { Log.Error(conn.Tag, "Libération d'une ressource", ex); }
            }
            conn.Cipher?.Dispose();
            client.Dispose();
            Log.Info(conn.Tag, "Connexion fermée");
        }
    }

    /// <summary>
    /// Sans trafic pendant 10 s, Windows sonde l'émetteur (4 essais, toutes les 2 s) et ferme la connexion s'il ne
    /// répond plus. Sinon une coupure Wi-Fi laisse une session morte, qui paraît connectée indéfiniment.
    /// Une coupure de quelques secondes est tolérée.
    /// </summary>
    internal static void EnableKeepAlive(Socket socket)
    {
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 10);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 2);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 4);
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
