using System.Buffers.Binary;
using System.Net;
using AirPlay2Win.Core.Timing;

namespace AirPlay2Win.Tests;

public class PtpTests
{
    /// <summary>Construit un message PTP v2 selon IEEE 1588-2008 (en-tête 34 octets + corps).</summary>
    private static byte[] Build(PtpMessageType type, ulong clockId, ushort seq, long timestampNs, bool twoStep = true, long correctionNs = 0, int length = 44)
    {
        var b = new byte[length];
        b[0] = (byte)type;
        b[1] = 0x02;
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(2), (ushort)length);
        b[6] = twoStep && type == PtpMessageType.Sync ? (byte)0x02 : (byte)0;
        BinaryPrimitives.WriteInt64BigEndian(b.AsSpan(8), correctionNs << 16);
        BinaryPrimitives.WriteUInt64BigEndian(b.AsSpan(20), clockId);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(28), 1);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(30), seq);
        b[33] = 0xFD; // logMessageInterval = -3 (8 par seconde)
        PtpMessage.WriteTimestamp(b.AsSpan(34), timestampNs);
        return b;
    }

    [Fact]
    public void Parse_Sync_et_Follow_Up()
    {
        var sync = PtpMessage.Parse(Build(PtpMessageType.Sync, 0xD4A33D1A62C80008, 42, 0, twoStep: true, correctionNs: 123))!;
        Assert.Equal(PtpMessageType.Sync, sync.Type);
        Assert.True(sync.TwoStep);
        Assert.Equal(123, sync.CorrectionNs);
        Assert.Equal(0xD4A33D1A62C80008UL, sync.ClockIdentity);
        Assert.Equal(42, sync.SequenceId);
        Assert.Equal(-3, sync.LogMessageInterval);

        var ts = 1_234_567L * 1_000_000_000 + 987_654_321;
        var fu = PtpMessage.Parse(Build(PtpMessageType.FollowUp, 1, 42, ts))!;
        Assert.Equal(PtpMessageType.FollowUp, fu.Type);
        Assert.Equal(ts, fu.TimestampNs);
    }

    [Fact]
    public void Parse_Announce()
    {
        var b = Build(PtpMessageType.Announce, 7, 1, 0, length: 64);
        b[47] = 248; b[48] = 248; b[52] = 239;
        BinaryPrimitives.WriteUInt64BigEndian(b.AsSpan(53), 0x1122334455667788);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(61), 0);
        var a = PtpMessage.Parse(b)!.Announce!;
        Assert.Equal(248, a.Priority1);
        Assert.Equal(239, a.Priority2);
        Assert.Equal(0x1122334455667788UL, a.GrandmasterIdentity);
    }

    [Fact]
    public void Message_invalide_ignore()
    {
        Assert.Null(PtpMessage.Parse(new byte[10]));
        var b = Build(PtpMessageType.Sync, 1, 1, 0);
        b[1] = 1; // PTP v1
        Assert.Null(PtpMessage.Parse(b));
    }

    [Fact]
    public void Estimateur_retrouve_l_offset_malgre_la_gigue_et_la_derive()
    {
        // Maître = local + 5 s + dérive 40 ppm ; transit 0,3 à 8 ms (Wi-Fi), 8 Sync/s pendant 60 s.
        var rng = new Random(1);
        var est = new ClockOffsetEstimator();
        const long trueOffset = 5_000_000_000;
        long local = 1_000_000_000;
        for (var i = 0; i < 480; i++)
        {
            local += 125_000_000;
            var master = local + trueOffset + (long)(local * 40e-6);
            var delay = 300_000 + (long)(rng.NextDouble() * rng.NextDouble() * 8_000_000);
            est.AddSample(local + delay, master - (local + delay));
        }
        var expected = trueOffset + (long)(local * 40e-6);
        Assert.InRange(est.OffsetNs!.Value, expected - 1_000_000, expected); // < 1 ms d'erreur
        Assert.InRange(est.DriftPpm!.Value, 30, 50);
    }

    [Fact]
    public void PtpClock_apparie_Sync_et_Follow_Up_par_numero_de_sequence()
    {
        using var clock = new PtpClock(); // pas démarré : on injecte les messages
        var from = new IPEndPoint(IPAddress.Loopback, 320);
        const ulong id = 0xABCDEF;
        var now = MonotonicClock.NowNs;
        for (ushort seq = 0; seq < 5; seq++)
        {
            var rx = now - (5 - seq) * 125_000_000L;
            var masterSend = rx + 2_000_000_000 - 500_000; // offset 2 s, transit 0,5 ms
            clock.Handle(Build(PtpMessageType.Sync, id, seq, 0, twoStep: true), rx, from);
            clock.Handle(Build(PtpMessageType.FollowUp, id, seq, masterSend), rx + 1000, from);
        }
        Assert.True(clock.TryGetOffset(id, out var off));
        Assert.Equal(2_000_000_000 - 500_000, off);
        Assert.True(clock.TryMasterToLocal(id, 10_000_000_000, out var local));
        Assert.Equal(10_000_000_000 - off, local);
        Assert.False(clock.TryGetOffset(0x999, out _));
    }

    [Theory]
    [InlineData(PtpMessageType.FollowUp)]
    [InlineData(PtpMessageType.Sync)]
    public void Des_messages_perdus_n_arretent_jamais_les_mesures(PtpMessageType lost)
    {
        // Pertes Wi-Fi : un message sur quatre manque pendant un moment, puis tout arrive.
        // Le numéro de séquence reboucle (65535 → 0) au passage.
        using var clock = new PtpClock();
        var from = new IPEndPoint(IPAddress.Loopback, 320);
        const ulong id = 0x77;
        const int count = 400, lossy = 200;
        var now = MonotonicClock.NowNs;
        for (var i = 0; i < count; i++)
        {
            var seq = unchecked((ushort)(65400 + i));
            var rx = now - (count - i) * 125_000_000L;
            var drop = i < lossy && i % 4 == 0;
            if (!(drop && lost == PtpMessageType.Sync))
                clock.Handle(Build(PtpMessageType.Sync, id, seq, 0, twoStep: true), rx, from);
            if (!(drop && lost == PtpMessageType.FollowUp))
                clock.Handle(Build(PtpMessageType.FollowUp, id, seq, rx + 3_000_000_000), rx + 1000, from);
        }
        Assert.Contains($" {count - lossy / 4} mesures", clock.DescribeClock(id));
        Assert.True(clock.TryGetOffset(id, out var off));
        Assert.Equal(3_000_000_000, off);
    }

    [Fact]
    public void Follow_Up_traite_avant_son_Sync_est_quand_meme_apparie()
    {
        // Sync (port 319) et Follow_Up (port 320) sont reçus par deux threads : l'ordre de traitement varie.
        using var clock = new PtpClock();
        var from = new IPEndPoint(IPAddress.Loopback, 320);
        const ulong id = 0x42;
        var now = MonotonicClock.NowNs;
        for (ushort seq = 0; seq < 6; seq++)
        {
            var rx = now - (6 - seq) * 125_000_000L;
            var fu = Build(PtpMessageType.FollowUp, id, seq, rx + 3_000_000_000);
            var sync = Build(PtpMessageType.Sync, id, seq, 0, twoStep: true);
            if (seq % 2 == 0)
            {
                clock.Handle(fu, rx + 50_000, from); // Follow_Up d'abord
                clock.Handle(sync, rx, from);
            }
            else
            {
                clock.Handle(sync, rx, from);
                clock.Handle(fu, rx + 50_000, from);
            }
        }
        Assert.True(clock.TryGetOffset(id, out var off));
        Assert.Equal(3_000_000_000, off);
        Assert.Contains("6 mesures", clock.DescribeClock(id));
    }
}
