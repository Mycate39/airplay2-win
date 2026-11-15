using AirPlay2Win.Core.Config;
using AirPlay2Win.Core.Crypto;
using AirPlay2Win.Core.Logging;
using AirPlay2Win.Core.Mdns;
using AirPlay2Win.Core.Network;
using AirPlay2Win.Core.Plist;
using AirPlay2Win.Core.Rtsp;

namespace AirPlay2Win.Core.AirPlay;

/// <summary>
/// Point d'entrée du récepteur : annonce mDNS + serveur RTSP + routage des requêtes.
/// Jalon 1 : visibilité (mDNS, GET /info). Jalon 2 : appairage transient, canal chiffré,
/// SETUP n°1 et canal d'événements. Le reste est journalisé en attendant les jalons suivants.
/// </summary>
public sealed class AirPlayReceiver : IAsyncDisposable
{
    private readonly ReceiverSettings _settings;
    private readonly ReceiverIdentity _identity;
    private readonly SelectedInterface _iface;
    private readonly ulong _features = AirPlayFeatures.Default;
    private readonly PortAllocator _ports;

    private RtspServer? _server;
    private MdnsService? _airplayService;
    private MdnsService? _raopService;

    public AirPlayReceiver(ReceiverSettings settings, ReceiverIdentity identity, SelectedInterface iface)
    {
        _settings = settings;
        _identity = identity;
        _iface = iface;
        _ports = new PortAllocator(settings.DynamicPortFirst, settings.DynamicPortLast);
    }

    /// <summary>Nom d'instance mDNS (les points casseraient le nom DNS).</summary>
    private string SafeName => _settings.Name.Replace('.', ' ').Trim();

    public async Task StartAsync(CancellationToken ct = default) => await StartAsync(advertise: true, ct);

    /// <param name="advertise">false pour les tests d'intégration (pas d'annonce mDNS).</param>
    internal async Task StartAsync(bool advertise, CancellationToken ct = default)
    {
        Log.Info("recepteur", $"Démarrage de « {_settings.Name} » — deviceid {_identity.DeviceId}, " +
                              $"features {AirPlayFeatures.ToTxt(_features)}, pk {_identity.PublicKeyHex}");

        _server = new RtspServer(_settings.RtspPort, HandleAsync, $"AirTunes/{_settings.SourceVersion}");
        _server.Start();
        if (!advertise) return;

        var port = (ushort)_settings.RtspPort;
        _airplayService = new MdnsService(SafeName, "_airplay._tcp", port, _iface.IPv4, _iface.Index);
        await _airplayService.RegisterAsync(TxtRecords.AirPlay(_identity, _settings, _features), ct);

        _raopService = new MdnsService($"{_identity.DeviceIdCompact}@{SafeName}", "_raop._tcp", port, _iface.IPv4, _iface.Index);
        await _raopService.RegisterAsync(TxtRecords.Raop(_identity, _settings, _features), ct);

        Log.Info("recepteur", "Prêt. Ouvre le menu AirPlay de l'iPhone (Centre de contrôle → sortie audio).");
    }

    /// <summary>État AirPlay d'une connexion de contrôle.</summary>
    private sealed class Session
    {
        public PairSetup? Pairing;
        public byte[]? SharedSecret;
        public EventChannel? Events;
        public Guid? GroupId;
    }

    private static Session SessionOf(RtspConnection conn) => (Session)(conn.Session ??= new Session());

    private async Task<RtspResponse> HandleAsync(RtspConnection conn, RtspRequest req)
    {
        if (req.Header("X-Apple-Client-Name") is { } name) conn.ClientName = name;

        return (req.Method, req.Path) switch
        {
            ("GET", "/info") => HandleGetInfo(conn, req),
            ("OPTIONS", _) => HandleOptions(),
            ("POST", "/feedback") => RtspResponse.Ok(),
            ("POST", "/pair-setup") => HandlePairSetup(conn, req),
            ("POST", "/pair-verify") => Logged(conn, req, 470, "pair-verify demandé : iOS veut un appairage HomeKit complet (pas encore géré)"),
            ("POST", "/fp-setup") => FairPlaySetup.Respond(req.Body, conn.Tag) is { } fp
                ? RtspResponse.Ok().WithBody(fp, "application/octet-stream")
                : Logged(conn, req, 400, "fp-setup non reconnu", LogLevel.Warn),
            ("POST", "/audioMode" or "/command" or "/configure") => Logged(conn, req, 200, "accepté sans traitement"),
            ("SETUP", _) => await HandleSetupAsync(conn, req),
            ("SETPEERS" or "SETPEERSX", _) => HandleSetPeers(conn, req),
            ("GET_PARAMETER", _) => HandleGetParameter(conn, req),
            ("SET_PARAMETER", _) => HandleSetParameter(conn, req),
            ("SETRATEANCHORTIME" or "SETRATEANCHORTI", _) => LoggedPlist(conn, req, "ancre de temps (utilisée au jalon 3)"),
            ("FLUSHBUFFERED" or "FLUSH" or "SETRATE" or "RECORD", _) => LoggedPlist(conn, req, "accepté, audio au jalon 3"),
            ("TEARDOWN", _) => await HandleTeardownAsync(conn, req),
            _ => NotYetImplemented(conn, req),
        };
    }

    private RtspResponse HandlePairSetup(RtspConnection conn, RtspRequest req)
    {
        var session = SessionOf(conn);
        if (Tlv8.Decode(req.Body).GetByte(TlvType.State) == 1)
            session.Pairing = new PairSetup(conn.Tag); // chaque M1 recommence un appairage
        if (session.Pairing is null)
            return Logged(conn, req, 470, "pair-setup sans M1 préalable");

        var reply = session.Pairing.Handle(req.Body);
        if (session.Pairing.SharedSecret is { } secret && session.SharedSecret is null)
        {
            session.SharedSecret = secret;
            // La réponse M4 part en clair ; le chiffrement démarre à la requête suivante.
            conn.PendingCipher = HapCipher.ForControlChannel(secret);
            Log.Info(conn.Tag, $"✔ Appairage transient réussi avec « {conn.ClientName ?? conn.Remote.ToString()} »");
        }
        return RtspResponse.Ok().WithBody(reply, "application/octet-stream");
    }

    private async Task<RtspResponse> HandleSetupAsync(RtspConnection conn, RtspRequest req)
    {
        var session = SessionOf(conn);
        if (session.SharedSecret is null)
            return Logged(conn, req, 470, "SETUP avant l'appairage");

        if (req.ReadPlist() is not Dictionary<string, object?> plist)
            return Logged(conn, req, 400, "SETUP sans plist");
        Log.Debug(conn.Tag, $"SETUP plist : {BinaryPlist.ToDebugString(MaskSecrets(plist))}");

        if (plist.TryGetValue("streams", out var streams))
        {
            // SETUP n°2 : description des flux audio (shk, ct, audioFormat…). Traité au jalon 3.
            Log.Warn(conn.Tag, $"SETUP n°2 (flux audio) reçu, à traiter au jalon 3 : {BinaryPlist.ToDebugString(MaskSecrets(streams))}");
            return RtspResponse.WithStatus(501);
        }

        // SETUP n°1 : session, horloge, groupe.
        var timing = plist.GetValueOrDefault("timingProtocol") as string ?? "?";
        if (plist.GetValueOrDefault("groupUUID") is string g && Guid.TryParse(g, out var gid)) session.GroupId = gid;
        Log.Info(conn.Tag, $"SETUP n°1 : timingProtocol={timing}, groupe={session.GroupId?.ToString() ?? "-"}, " +
                           $"groupContainsGroupLeader={plist.GetValueOrDefault("groupContainsGroupLeader")}, " +
                           $"émetteur « {plist.GetValueOrDefault("name")} » ({plist.GetValueOrDefault("model")})");
        if (timing == "NTP")
            Log.Warn(conn.Tag, "Horloge NTP demandée : seul PTP est prévu (émetteur ancien ?)");

        if (session.Events is not null)
        {
            conn.Resources.Remove(session.Events);
            await session.Events.DisposeAsync();
        }
        session.Events = new EventChannel(_ports, session.SharedSecret, conn.Tag);
        conn.Resources.Add(session.Events);

        var response = new Dictionary<string, object?>
        {
            ["eventPort"] = session.Events.Port,
            ["timingPort"] = 0,
        };
        if (timing == "PTP")
        {
            var addresses = new List<object?> { conn.Local.Address.ToString() };
            foreach (var a in new[] { _iface.IPv4 }.Concat(_iface.IPv6))
                if (!addresses.Contains(a.ToString())) addresses.Add(a.ToString());
            response["timingPeerInfo"] = new Dictionary<string, object?>
            {
                ["Addresses"] = addresses,
                ["ID"] = conn.Local.Address.ToString(),
            };
        }
        Log.Info(conn.Tag, $"SETUP n°1 → eventPort {session.Events.Port}");
        return RtspResponse.Ok().WithPlist(response);
    }

    private static RtspResponse HandleSetPeers(RtspConnection conn, RtspRequest req)
    {
        var peers = req.ReadPlist();
        Log.Info(conn.Tag, $"{req.Method} : horloges PTP du groupe = {BinaryPlist.ToDebugString(peers)} (utilisé au jalon 4)");
        return RtspResponse.Ok();
    }

    private RtspResponse HandleGetParameter(RtspConnection conn, RtspRequest req)
    {
        var text = System.Text.Encoding.UTF8.GetString(req.Body).Trim();
        Log.Debug(conn.Tag, $"GET_PARAMETER « {text} »");
        if (text == "volume")
            return RtspResponse.Ok().WithBody(System.Text.Encoding.ASCII.GetBytes(
                $"volume: {_settings.InitialVolume.ToString("F6", System.Globalization.CultureInfo.InvariantCulture)}\r\n"), "text/parameters");
        return RtspResponse.Ok();
    }

    private static RtspResponse HandleSetParameter(RtspConnection conn, RtspRequest req)
    {
        if (req.Header("Content-Type") == "text/parameters")
            Log.Info(conn.Tag, $"SET_PARAMETER « {System.Text.Encoding.UTF8.GetString(req.Body).Trim()} »");
        else
            Log.Debug(conn.Tag, $"SET_PARAMETER {req.Header("Content-Type")} ({req.Body.Length} octets)");
        return RtspResponse.Ok();
    }

    private static async Task<RtspResponse> HandleTeardownAsync(RtspConnection conn, RtspRequest req)
    {
        var plist = req.ReadPlist();
        Log.Info(conn.Tag, $"TEARDOWN {BinaryPlist.ToDebugString(plist)}");
        var session = SessionOf(conn);
        var onlyStreams = plist is Dictionary<string, object?> d && d.ContainsKey("streams");
        if (!onlyStreams && session.Events is not null)
        {
            conn.Resources.Remove(session.Events);
            await session.Events.DisposeAsync();
            session.Events = null;
        }
        return RtspResponse.Ok();
    }

    private static RtspResponse LoggedPlist(RtspConnection conn, RtspRequest req, string note)
    {
        var plist = req.HasBinaryPlist ? BinaryPlist.ToDebugString(req.ReadPlist()) : $"{req.Body.Length} octets";
        Log.Info(conn.Tag, $"{req.Method} ({note}) : {plist}");
        return RtspResponse.Ok();
    }

    private static RtspResponse Logged(RtspConnection conn, RtspRequest req, int status, string note, LogLevel level = LogLevel.Info)
    {
        Log.Write(level, conn.Tag, $"{req.Method} {req.Path} → {status} : {note}");
        if (req.Body.Length > 0) Log.Debug(conn.Tag, $"  corps : {Log.Hex(req.Body)}");
        return RtspResponse.WithStatus(status);
    }

    /// <summary>Copie d'un plist où les clés de session (shk) sont masquées, pour les logs.</summary>
    private static object? MaskSecrets(object? o) => o switch
    {
        Dictionary<string, object?> d => d.ToDictionary(kv => kv.Key,
            kv => kv.Key == "shk" && kv.Value is byte[] b ? $"<clé {b.Length} octets masquée>" : MaskSecrets(kv.Value)),
        List<object?> l => l.Select(MaskSecrets).ToList(),
        _ => o,
    };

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
