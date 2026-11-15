using AirPlay2Win.Core.Config;
using AirPlay2Win.Core.Logging;
using AirPlay2Win.Core.Mdns;
using AirPlay2Win.Core.Network;
using AirPlay2Win.Core.Plist;
using AirPlay2Win.Core.Rtsp;

namespace AirPlay2Win.Core.AirPlay;

/// <summary>
/// Point d'entrée du récepteur : annonce mDNS + serveur RTSP + routage des requêtes.
/// Jalon 1 : visibilité (mDNS, GET /info, OPTIONS). Les autres requêtes sont journalisées
/// puis refusées (501) en attendant les jalons suivants.
/// </summary>
public sealed class AirPlayReceiver : IAsyncDisposable
{
    private readonly ReceiverSettings _settings;
    private readonly ReceiverIdentity _identity;
    private readonly SelectedInterface _iface;
    private readonly ulong _features = AirPlayFeatures.Default;

    private RtspServer? _server;
    private MdnsService? _airplayService;
    private MdnsService? _raopService;

    public AirPlayReceiver(ReceiverSettings settings, ReceiverIdentity identity, SelectedInterface iface)
    {
        _settings = settings;
        _identity = identity;
        _iface = iface;
    }

    /// <summary>Nom d'instance mDNS (les points casseraient le nom DNS).</summary>
    private string SafeName => _settings.Name.Replace('.', ' ').Trim();

    public async Task StartAsync(CancellationToken ct = default)
    {
        Log.Info("recepteur", $"Démarrage de « {_settings.Name} » — deviceid {_identity.DeviceId}, " +
                              $"features {AirPlayFeatures.ToTxt(_features)}, pk {_identity.PublicKeyHex}");

        _server = new RtspServer(_settings.RtspPort, HandleAsync, $"AirTunes/{_settings.SourceVersion}");
        _server.Start();

        var port = (ushort)_settings.RtspPort;
        _airplayService = new MdnsService(SafeName, "_airplay._tcp", port, _iface.IPv4, _iface.Index);
        await _airplayService.RegisterAsync(TxtRecords.AirPlay(_identity, _settings, _features), ct);

        _raopService = new MdnsService($"{_identity.DeviceIdCompact}@{SafeName}", "_raop._tcp", port, _iface.IPv4, _iface.Index);
        await _raopService.RegisterAsync(TxtRecords.Raop(_identity, _settings, _features), ct);

        Log.Info("recepteur", "Prêt. Ouvre le menu AirPlay de l'iPhone (Centre de contrôle → sortie audio).");
    }

    private Task<RtspResponse> HandleAsync(RtspConnection conn, RtspRequest req)
    {
        if (req.Header("X-Apple-Client-Name") is { } name) conn.ClientName = name;

        var response = (req.Method, req.Path) switch
        {
            ("GET", "/info") => HandleGetInfo(conn, req),
            ("OPTIONS", _) => HandleOptions(),
            ("POST", "/feedback") => RtspResponse.Ok(),
            _ => NotYetImplemented(conn, req),
        };
        return Task.FromResult(response);
    }

    private RtspResponse HandleOptions()
    {
        var r = RtspResponse.Ok();
        r.Headers["Public"] = "ANNOUNCE, SETUP, RECORD, PAUSE, FLUSH, FLUSHBUFFERED, TEARDOWN, OPTIONS, " +
                              "POST, GET, PUT, SET_PARAMETER, GET_PARAMETER, SETPEERS, SETPEERSX, SETRATEANCHORTIME";
        return r;
    }

    private RtspResponse HandleGetInfo(RtspConnection conn, RtspRequest req)
    {
        // Étape 1 : l'iPhone envoie un plist { qualifier: ["txtAirPlay"] }. Étape 2 : corps vide.
        var stage = "2 (sans plist)";
        if (req.HasBinaryPlist)
        {
            var plist = req.ReadPlist();
            stage = "1 (qualifier)";
            Log.Debug(conn.Tag, $"GET /info plist reçu : {BinaryPlist.ToDebugString(plist)}");
        }
        Log.Info(conn.Tag, $"GET /info étape {stage} de {conn.Remote} (User-Agent : {req.Header("User-Agent") ?? "?"})");

        var info = BuildInfo(conn);
        return RtspResponse.Ok().WithPlist(info);
    }

    /// <summary>Contenu de GET /info, d'après generateInfoPlist() et plists/get_info_response.xml de shairport-sync (MIT).</summary>
    internal Dictionary<string, object?> BuildInfo(RtspConnection? conn)
    {
        return new Dictionary<string, object?>
        {
            ["playbackCapabilities"] = new Dictionary<string, object?>
            {
                ["supportsInterstitials"] = false,
                ["supportsFPSSecureStop"] = false,
                ["supportsUIForAudioOnlyContent"] = false,
            },
            ["canRecordScreenStream"] = false,
            ["keepAliveSendStatsAsBody"] = false,
            ["protocolVersion"] = "1.1",
            ["screenDemoMode"] = false,
            ["receiverHDRCapability"] = "4k60",
            ["psi"] = _identity.Psi.ToString(),
            ["featuresEx"] = AirPlayFeatures.ToFex(_features),
            ["features"] = (long)_features,
            ["statusFlags"] = (long)AirPlayFeatures.StatusFlags,
            ["deviceID"] = _identity.DeviceId,
            ["pi"] = _identity.Pi.ToString(),
            ["name"] = _settings.Name,
            ["model"] = _settings.Model,
            ["pk"] = _identity.Ed25519PublicKey,
            ["senderAddress"] = conn is null ? "" : $"{conn.Remote.Address}:{conn.Remote.Port}",
            ["initialVolume"] = _settings.InitialVolume,
            ["vv"] = 0,
            ["volumeControlType"] = 3,
            ["supportedFormats"] = new Dictionary<string, object?>
            {
                ["audioStream"] = (long)AirPlayFeatures.AudioStreamFormats,
                ["bufferStream"] = (long)AirPlayFeatures.BufferStreamFormats,
            },
            ["txtAirPlay"] = TxtRecords.EncodeWire(TxtRecords.AirPlay(_identity, _settings, _features)),
        };
    }

    private static RtspResponse NotYetImplemented(RtspConnection conn, RtspRequest req)
    {
        var hint = req.Path switch
        {
            "/pair-setup" or "/pair-verify" => " → appairage, prévu au jalon 2",
            "/fp-setup" => " → FairPlay demandé par iOS (risque R1 de PROTOCOLE.md, à noter !)",
            _ when req.Method == "SETUP" => " → prévu aux jalons 2/3",
            _ => "",
        };
        Log.Warn(conn.Tag, $"Non implémenté : {req.Method} {req.Path} (X-Apple-HKP={req.Header("X-Apple-HKP") ?? "-"}){hint}");
        if (req.Body.Length > 0) Log.Debug(conn.Tag, $"  corps : {Log.Hex(req.Body)}");
        return RtspResponse.WithStatus(501);
    }

    public async ValueTask DisposeAsync()
    {
        Log.Info("recepteur", "Arrêt…");
        if (_raopService is not null) await _raopService.DisposeAsync();
        if (_airplayService is not null) await _airplayService.DisposeAsync();
        if (_server is not null) await _server.DisposeAsync();
    }
}
