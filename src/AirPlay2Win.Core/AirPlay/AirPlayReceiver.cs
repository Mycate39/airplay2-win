using AirPlay2Win.Core.Audio;
using AirPlay2Win.Core.Config;
using AirPlay2Win.Core.Crypto;
using AirPlay2Win.Core.Logging;
using AirPlay2Win.Core.Mdns;
using AirPlay2Win.Core.Network;
using AirPlay2Win.Core.Plist;
using AirPlay2Win.Core.Rtsp;
using AirPlay2Win.Core.Timing;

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
    private readonly PtpClock _ptp = new();
    private readonly LastVolume _lastVolume = new();

    private RtspServer? _server;
    private MdnsService? _airplayService;
    private MdnsService? _raopService;

    public AirPlayReceiver(ReceiverSettings settings, ReceiverIdentity identity, SelectedInterface iface)
    {
        _settings = settings;
        _identity = identity;
        _iface = iface;
        _ports = new PortAllocator(settings.DynamicPortFirst, settings.DynamicPortLast);
        _volume = _lastVolume.Load() ?? settings.InitialVolume;
    }

    /// <summary>Nom d'instance mDNS (les points casseraient le nom DNS).</summary>
    private string SafeName => _settings.Name.Replace('.', ' ').Trim();

    public async Task StartAsync(CancellationToken ct = default) => await StartAsync(advertise: true, ct);

    /// <param name="advertise">false pour les tests d'intégration (pas d'annonce mDNS).</param>
    internal async Task StartAsync(bool advertise, CancellationToken ct = default)
    {
        Log.Info("recepteur", $"Démarrage de « {_settings.Name} » — deviceid {_identity.DeviceId}, " +
                              $"features {AirPlayFeatures.ToTxt(_features)}, pk {_identity.PublicKeyHex}");

        if (advertise)
        {
            MfAudioDecoder.LogAvailability();
            _ptp.Start();
        }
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
        public readonly List<AudioStream> Streams = new();
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<RtspConnection, Session> _sessions = new();

    /// <summary>Retire la session de la liste des sessions actives à la fermeture de la connexion.</summary>
    private sealed class SessionTracker(AirPlayReceiver owner, RtspConnection conn) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            owner._sessions.TryRemove(conn, out var session);
            if (conn.Lost && session is { Streams.Count: > 0 }) _ = Task.Run(owner.ReannounceAsync);
            owner.StatusChanged?.Invoke();
            return ValueTask.CompletedTask;
        }
    }

    private readonly SemaphoreSlim _announceGate = new(1, 1);
    private bool _disposed;

    /// <summary>
    /// Après la perte d'un émetteur en pleine lecture (Wi-Fi coupé), retire puis refait l'annonce mDNS :
    /// l'iPhone oublie l'ancienne entrée et peut se reconnecter. Rien si une autre session est ouverte.
    /// </summary>
    private async Task ReannounceAsync()
    {
        await _announceGate.WaitAsync();
        try
        {
            if (_disposed || !_sessions.IsEmpty || _airplayService is null || _raopService is null) return;
            Log.Info("recepteur", "Émetteur perdu : nouvelle annonce sur le réseau");
            await _airplayService.UpdateAsync(TxtRecords.AirPlay(_identity, _settings, _features));
            await _raopService.UpdateAsync(TxtRecords.Raop(_identity, _settings, _features));
        }
        catch (Exception ex) { Log.Error("recepteur", "Nouvelle annonce impossible", ex); }
        finally { _announceGate.Release(); }
    }

    /// <summary>Déclenché quand une session démarre, change ou se termine (pour l'interface).</summary>
    public event Action? StatusChanged;

    public sealed record SessionInfo(string Client, string Remote, bool Paired, string? Stream, bool Playing, double? SyncErrorMs, double BufferedSeconds, string? AutoLatency, double? CatchUpSeconds);
    public sealed record Snapshot(string Name, bool PtpRunning, IReadOnlyList<SessionInfo> Sessions);

    /// <summary>État courant, pour l'interface (lecture seule).</summary>
    public Snapshot GetSnapshot()
    {
        var list = _sessions.Select(kv =>
        {
            var (conn, s) = (kv.Key, kv.Value);
            var stream = s.Streams.FirstOrDefault();
            return new SessionInfo(conn.ClientName ?? conn.Remote.Address.ToString(), conn.Remote.ToString(), s.SharedSecret is not null,
                stream?.Description, stream?.Player.IsPlaying ?? false, stream?.Player.LastSyncErrorMs, stream?.Player.BufferedSeconds ?? 0, stream?.Player.AutoLatencyStatus, stream?.Player.CatchUpSeconds);
        }).ToList();
        return new Snapshot(_settings.Name, _ptp.IsRunning, list);
    }

    /// <summary>Applique à chaud les réglages qui ne demandent pas de redémarrage (latence, volume local, plage de volume).</summary>
    public void ApplyLiveSettings()
    {
        foreach (var s in _sessions.Values)
            foreach (var st in s.Streams)
                ApplyPlayerSettings(st.Player);
        Log.Info("recepteur", $"Réglages appliqués : latence {_settings.ManualLatencyMs:F0} ms{(_settings.AutoLatency ? " + automatique" : "")}, volume local {_settings.LocalGainPercent:F0} %, plage {_settings.VolumeRangeDb:F0} dB");
    }

    private void ApplyPlayerSettings(AudioPlayer p)
    {
        p.ExtraLatencyMs = _settings.ManualLatencyMs;
        p.AutoLatency = _settings.AutoLatency;
        p.VolumeRangeDb = _settings.VolumeRangeDb;
        p.LocalGain = Math.Clamp((float)(_settings.LocalGainPercent / 100.0), 0f, AudioPlayer.MaxLocalGain);
        p.SetVolume(_volume);
    }

    /// <summary>Volume AirPlay courant (dB, -30..0, -144 = muet), commun à toutes les sessions.</summary>
    private double _volume;

    private Session SessionOf(RtspConnection conn)
    {
        if (conn.Session is Session existing) return existing;
        var s = new Session();
        conn.Session = s;
        _sessions[conn] = s;
        conn.Resources.Add(new SessionTracker(this, conn));
        return s;
    }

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
            ("SETRATEANCHORTIME" or "SETRATEANCHORTI", _) => HandleSetRateAnchorTime(conn, req),
            ("FLUSHBUFFERED", _) => HandleFlushBuffered(conn, req),
            ("FLUSH", _) => HandleFlush(conn, req),
            ("SETRATE" or "RECORD", _) => LoggedPlist(conn, req, "accepté"),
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
            StatusChanged?.Invoke();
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
            return await HandleSetupStreamsAsync(conn, session, streams as List<object?>);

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

    /// <summary>SETUP n°2 : création des flux audio décrits dans « streams ».</summary>
    private async Task<RtspResponse> HandleSetupStreamsAsync(RtspConnection conn, Session session, List<object?>? streams)
    {
        if (streams is not { Count: > 0 })
        {
            Log.Warn(conn.Tag, "SETUP n°2 : tableau streams vide");
            return RtspResponse.WithStatus(400);
        }

        var responses = new List<object?>();
        foreach (var item in streams)
        {
            if (item is not Dictionary<string, object?> s) continue;
            var type = (int)(s.GetValueOrDefault("type") as long? ?? 0);

            if (type == 130)
            {
                Log.Info(conn.Tag, "SETUP flux 130 (télécommande) : accepté sans traitement");
                responses.Add(new Dictionary<string, object?> { ["type"] = 130L });
                continue;
            }
            if (s.GetValueOrDefault("shk") is not byte[] shk || shk.Length != 32)
            {
                Log.Warn(conn.Tag, "SETUP n°2 : pas de clé shk de 32 octets");
                return RtspResponse.WithStatus(400);
            }

            var audioFormat = s.GetValueOrDefault("audioFormat") as long? ?? 0;
            var ct = (int)(s.GetValueOrDefault("ct") as long? ?? 0);
            var sr = (int)(s.GetValueOrDefault("sr") as long? ?? (audioFormat is 0x800000 or 0x200000 ? 48000 : 44100));
            var spf = (int)(s.GetValueOrDefault("spf") as long? ?? (ct == StreamFormat.CtAac ? 1024 : 352));
            var format = new StreamFormat(type, ct, audioFormat, sr, spf);
            Log.Info(conn.Tag, $"SETUP n°2 : flux {format.Describe()}, latence {s.GetValueOrDefault("latencyMin")}–{s.GetValueOrDefault("latencyMax")} échantillons");

            foreach (var old in session.Streams) await DisposeStreamAsync(conn, old);
            session.Streams.Clear();

            AudioStream stream;
            try
            {
                stream = type switch
                {
                    StreamFormat.TypeRealtime => new RealtimeAudioStream(conn.Tag, format, shk, _ports, OutputOptions),
                    StreamFormat.TypeBuffered => new BufferedAudioStream(conn.Tag, format, shk, _ports, OutputOptions),
                    _ => throw new NotSupportedException($"type de flux {type}"),
                };
            }
            catch (Exception ex)
            {
                Log.Error(conn.Tag, $"Impossible de créer le flux {format.Describe()}", ex);
                return RtspResponse.WithStatus(453);
            }

            session.Streams.Add(stream);
            ApplyPlayerSettings(stream.Player);
            StatusChanged?.Invoke();
            conn.Resources.Add(stream);

            var r = new Dictionary<string, object?>
            {
                ["type"] = (long)type,
                ["dataPort"] = (long)stream.DataPort,
                ["controlPort"] = (long)stream.ControlPort,
            };
            if (type == StreamFormat.TypeBuffered) r["audioBufferSize"] = (long)BufferedAudioStream.AudioBufferSize;
            responses.Add(r);
            Log.Info(conn.Tag, $"SETUP n°2 → dataPort {stream.DataPort}, controlPort {stream.ControlPort}");
        }
        return RtspResponse.Ok().WithPlist(new Dictionary<string, object?> { ["streams"] = responses });
    }

    private AudioOutputOptions OutputOptions =>
        new(_settings.OutputDeviceId, _volume, _settings.VolumeRangeDb, _settings.ManualLatencyMs, _settings.AutoLatency, _ptp.IsRunning ? _ptp : null);

    private static async Task DisposeStreamAsync(RtspConnection conn, AudioStream stream)
    {
        conn.Resources.Remove(stream);
        await stream.DisposeAsync();
    }

    private RtspResponse HandleSetRateAnchorTime(RtspConnection conn, RtspRequest req)
    {
        if (req.ReadPlist() is not Dictionary<string, object?> p) return RtspResponse.Ok();
        var rate = p.GetValueOrDefault("rate") as long? ?? 0;
        var rtpTime = p.GetValueOrDefault("rtpTime") as long?;
        Log.Info(conn.Tag, $"SETRATEANCHORTIME rate={rate} rtpTime={rtpTime} networkTime={p.GetValueOrDefault("networkTimeSecs")}.{p.GetValueOrDefault("networkTimeFrac")} " +
                           $"timeline={p.GetValueOrDefault("networkTimeTimelineID")}");
        // Heure réseau : secondes + fraction binaire sur 64 bits, dans la base de l'horloge networkTimeTimelineID.
        long? networkNs = null;
        if (p.GetValueOrDefault("networkTimeSecs") is long secs)
        {
            var frac = p.GetValueOrDefault("networkTimeFrac") switch { long l => unchecked((ulong)l), ulong u => u, _ => 0UL };
            networkNs = secs * 1_000_000_000L + (long)(((UInt128)frac * 1_000_000_000UL) >> 64);
        }
        var timeline = p.GetValueOrDefault("networkTimeTimelineID") switch { long l => unchecked((ulong)l), ulong u => u, _ => (ulong?)null };
        if (timeline is { } clockId && networkNs is { } ns && rtpTime is { } anchorRtp)
        {
            Log.Info(conn.Tag, $"Horloge de référence : {_ptp.DescribeClock(clockId)}");
            foreach (var s in SessionOf(conn).Streams) s.Player.SetAnchor(clockId, (uint)anchorRtp, ns);
        }
        foreach (var s in SessionOf(conn).Streams)
        {
            if ((rate & 1) == 1 && rtpTime is { } t) s.Player.StartAt((uint)t);
            else if ((rate & 1) == 0) s.Player.Pause();
        }
        return RtspResponse.Ok();
    }

    private RtspResponse HandleFlushBuffered(RtspConnection conn, RtspRequest req)
    {
        var p = req.ReadPlist() as Dictionary<string, object?>;
        Log.Info(conn.Tag, $"FLUSHBUFFERED {BinaryPlist.ToDebugString(p)}");
        if (p?.GetValueOrDefault("flushUntilTS") is long until)
            foreach (var s in SessionOf(conn).Streams)
                if (p.GetValueOrDefault("flushUntilSeq") is long untilSeq)
                    s.Player.FlushSequences((int?)(p.GetValueOrDefault("flushFromSeq") as long?), (int)untilSeq, (uint)until);
                else
                    s.Player.FlushUntil((uint)until);
        return RtspResponse.Ok();
    }

    private RtspResponse HandleFlush(RtspConnection conn, RtspRequest req)
    {
        Log.Info(conn.Tag, $"FLUSH {req.Header("RTP-Info") ?? ""}");
        foreach (var s in SessionOf(conn).Streams) s.Player.Clear();
        return RtspResponse.Ok();
    }

    private RtspResponse HandleSetPeers(RtspConnection conn, RtspRequest req)
    {
        var peers = req.ReadPlist();
        Log.Info(conn.Tag, $"{req.Method} : pairs PTP du groupe = {BinaryPlist.ToDebugString(peers)}");
        if (!_ptp.IsRunning) Log.Warn(conn.Tag, "Horloge PTP arrêtée (ports 319/320 indisponibles) : pas de synchronisation possible");
        return RtspResponse.Ok();
    }

    private RtspResponse HandleGetParameter(RtspConnection conn, RtspRequest req)
    {
        var text = System.Text.Encoding.UTF8.GetString(req.Body).Trim();
        Log.Debug(conn.Tag, $"GET_PARAMETER « {text} »");
        if (text == "volume")
            return RtspResponse.Ok().WithBody(System.Text.Encoding.ASCII.GetBytes(
                $"volume: {_volume.ToString("F6", System.Globalization.CultureInfo.InvariantCulture)}\r\n"), "text/parameters");
        return RtspResponse.Ok();
    }

    private RtspResponse HandleSetParameter(RtspConnection conn, RtspRequest req)
    {
        if (req.Header("Content-Type") == "text/parameters")
        {
            var text = System.Text.Encoding.UTF8.GetString(req.Body).Trim();
            Log.Info(conn.Tag, $"SET_PARAMETER « {text} »");
            if (text.StartsWith("volume:", StringComparison.OrdinalIgnoreCase) &&
                double.TryParse(text["volume:".Length..].Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v))
            {
                _volume = v;
                _lastVolume.Set(v);
                foreach (var s in SessionOf(conn).Streams) s.Player.SetVolume(v);
                Log.Info(conn.Tag, $"Volume {v:F1} dB AirPlay → gain {AudioPlayer.GainFromAirPlayVolume(v, _settings.VolumeRangeDb):F3}");
            }
        }
        else
            Log.Debug(conn.Tag, $"SET_PARAMETER {req.Header("Content-Type")} ({req.Body.Length} octets)");
        return RtspResponse.Ok();
    }

    private async Task<RtspResponse> HandleTeardownAsync(RtspConnection conn, RtspRequest req)
    {
        var plist = req.ReadPlist();
        Log.Info(conn.Tag, $"TEARDOWN {BinaryPlist.ToDebugString(plist)}");
        var session = SessionOf(conn);
        var onlyStreams = plist is Dictionary<string, object?> d && d.ContainsKey("streams");
        foreach (var s in session.Streams) await DisposeStreamAsync(conn, s);
        session.Streams.Clear();
        StatusChanged?.Invoke();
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
            ["initialVolume"] = _volume,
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
        await _announceGate.WaitAsync(); // laisse finir une annonce en cours
        _disposed = true;
        _announceGate.Release();
        if (_raopService is not null) await _raopService.DisposeAsync();
        if (_airplayService is not null) await _airplayService.DisposeAsync();
        if (_server is not null) await _server.DisposeAsync();
        _ptp.Dispose();
        _lastVolume.Dispose();
    }
}
