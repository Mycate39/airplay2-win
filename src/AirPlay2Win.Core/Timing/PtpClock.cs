using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using AirPlay2Win.Core.Logging;

namespace AirPlay2Win.Core.Timing;

/// <summary>
/// Suivi passif des horloges PTP du groupe AirPlay 2 (équivalent de NQPTP, réimplémenté) :
/// écoute UDP 319 (Sync) et 320 (Follow_Up, Announce), horodatage local à la réception,
/// estimation de l'offset de chaque horloge identifiée par son clockIdentity.
/// L'émetteur désigne l'horloge de référence par networkTimeTimelineID (SETRATEANCHORTIME) ou
/// par le clockId des paquets 0xd7 (flux realtime).
/// </summary>
public sealed class PtpClock : IDisposable
{
    private const string Tag = "ptp";

    private sealed class ClockState
    {
        public readonly object Lock = new();
        public readonly ClockOffsetEstimator Estimator = new();
        public readonly Dictionary<ushort, (long RxNs, long CorrectionNs)> PendingSyncs = new();
        public EndPoint? Source;
        public PtpAnnounce? Announce;
        public long Syncs, FollowUps, Announces;
    }

    private readonly ConcurrentDictionary<ulong, ClockState> _clocks = new();
    private readonly List<Socket> _sockets = new();
    private readonly List<Thread> _threads = new();
    private volatile bool _running;
    private Timer? _statsTimer;

    public bool IsRunning => _running;

    /// <summary>Ouvre les ports 319/320. Renvoie false (sans exception) s'ils sont indisponibles.</summary>
    public bool Start()
    {
        try
        {
            foreach (var port in new[] { 319, 320 })
            {
                var s = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp) { DualMode = true };
                s.Bind(new IPEndPoint(IPAddress.IPv6Any, port));
                s.ReceiveBufferSize = 1 << 18;
                _sockets.Add(s);
            }
        }
        catch (SocketException ex)
        {
            Log.Error(Tag, "Ports PTP 319/320 indisponibles : pas de synchronisation multi-pièces possible", ex);
            foreach (var s in _sockets) s.Dispose();
            _sockets.Clear();
            return false;
        }

        _running = true;
        foreach (var s in _sockets)
        {
            var t = new Thread(() => ReceiveLoop(s))
            {
                IsBackground = true,
                Priority = ThreadPriority.Highest, // horodatage au plus près de la réception
                Name = $"ptp-{((IPEndPoint)s.LocalEndPoint!).Port}",
            };
            _threads.Add(t);
            t.Start();
        }
        _statsTimer = new Timer(_ => LogStats(), null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15));
        Log.Info(Tag, "Horloge PTP en écoute sur UDP 319/320");
        return true;
    }

    private void ReceiveLoop(Socket socket)
    {
        var buffer = new byte[2048];
        EndPoint from = new IPEndPoint(IPAddress.IPv6Any, 0);
        while (_running)
        {
            int n;
            long rx;
            try
            {
                n = socket.ReceiveFrom(buffer, ref from);
                rx = MonotonicClock.NowNs;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset) { continue; }
            catch (Exception) when (!_running) { break; }
            catch (Exception ex)
            {
                Log.Error(Tag, "Réception PTP", ex);
                continue;
            }
            try { Handle(buffer.AsSpan(0, n), rx, from); }
            catch (Exception ex) { Log.Error(Tag, "Message PTP invalide", ex); }
        }
    }

    internal void Handle(ReadOnlySpan<byte> data, long rxNs, EndPoint from)
    {
        if (PtpMessage.Parse(data) is not { } m) return;
        if (!_clocks.TryGetValue(m.ClockIdentity, out var state))
        {
            var created = new ClockState();
            state = _clocks.GetOrAdd(m.ClockIdentity, created);
            if (ReferenceEquals(state, created)) Log.Info(Tag, $"Nouvelle horloge PTP {m.ClockIdentity:X16} vue depuis {from}");
        }

        lock (state.Lock)
        {
            state.Source = from;
            switch (m.Type)
            {
                case PtpMessageType.Sync:
                    state.Syncs++;
                    if (m.TwoStep)
                    {
                        state.PendingSyncs[m.SequenceId] = (rxNs, m.CorrectionNs);
                        if (state.PendingSyncs.Count > 16)
                            foreach (var k in state.PendingSyncs.Keys.Take(state.PendingSyncs.Count - 16).ToList())
                                state.PendingSyncs.Remove(k);
                    }
                    else if (m.TimestampNs is { } origin)
                    {
                        state.Estimator.AddSample(rxNs, origin + m.CorrectionNs - rxNs);
                    }
                    break;

                case PtpMessageType.FollowUp:
                    state.FollowUps++;
                    if (m.TimestampNs is { } precise && state.PendingSyncs.Remove(m.SequenceId, out var sync))
                        state.Estimator.AddSample(sync.RxNs, precise + sync.CorrectionNs + m.CorrectionNs - sync.RxNs);
                    break;

                case PtpMessageType.Announce:
                    state.Announces++;
                    if (state.Announce is null || state.Announce.GrandmasterIdentity != m.Announce!.GrandmasterIdentity)
                        Log.Info(Tag, $"Announce de {m.ClockIdentity:X16} : grandmaster {m.Announce!.GrandmasterIdentity:X16}, " +
                                      $"priorité {m.Announce.Priority1}/{m.Announce.Priority2}, classe {m.Announce.ClockClass}, étapes {m.Announce.StepsRemoved}");
                    state.Announce = m.Announce;
                    break;
            }
        }
    }

    /// <summary>Offset (maître − local, en ns) de l'horloge demandée, s'il est fiable.</summary>
    public bool TryGetOffset(ulong clockId, out long offsetNs)
    {
        offsetNs = 0;
        if (!_clocks.TryGetValue(clockId, out var s)) return false;
        lock (s.Lock)
        {
            if (s.Estimator.OffsetNs is not { } o || s.Estimator.SampleCount < 3) return false;
            if (MonotonicClock.NowNs - s.Estimator.LastSampleLocalNs > 5_000_000_000) return false; // horloge muette
            offsetNs = o;
            return true;
        }
    }

    public bool TryMasterToLocal(ulong clockId, long masterNs, out long localNs)
    {
        localNs = 0;
        if (!TryGetOffset(clockId, out var o)) return false;
        localNs = masterNs - o;
        return true;
    }

    public bool TryLocalToMaster(ulong clockId, long localNs, out long masterNs)
    {
        masterNs = 0;
        if (!TryGetOffset(clockId, out var o)) return false;
        masterNs = localNs + o;
        return true;
    }

    public string DescribeClock(ulong clockId)
    {
        if (!_clocks.TryGetValue(clockId, out var s)) return $"{clockId:X16} : jamais vue (aucun Sync reçu ; pare-feu UDP 319/320 ?)";
        lock (s.Lock)
            return $"{clockId:X16} depuis {s.Source} : {s.Syncs} Sync, {s.FollowUps} Follow_Up, {s.Announces} Announce, " +
                   $"offset {(s.Estimator.OffsetNs is { } o ? $"{o / 1e6:F3} ms" : "?")}, gigue {s.Estimator.JitterNs / 1e6:F2} ms, " +
                   $"dérive {(s.Estimator.DriftPpm is { } d ? $"{d:F1} ppm" : "?")}";
    }

    private void LogStats()
    {
        if (_clocks.IsEmpty)
        {
            Log.Debug(Tag, "Aucune horloge PTP vue pour l'instant");
            return;
        }
        foreach (var id in _clocks.Keys) Log.Debug(Tag, DescribeClock(id));
    }

    public void Dispose()
    {
        _running = false;
        _statsTimer?.Dispose();
        foreach (var s in _sockets) s.Dispose();
        foreach (var t in _threads) t.Join(500);
    }
}
