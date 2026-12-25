using System.Buffers.Binary;
using System.Net;
using AirPlay2Win.Core.Audio;
using AirPlay2Win.Core.Timing;

namespace AirPlay2Win.Tests;

/// <summary>
/// Lecture calée sur PTP, sans carte son : on appelle Render() comme le ferait WASAPI, avec
/// l'instant où chaque bloc sera entendu, et on vérifie quel échantillon sort.
/// Chaque échantillon vaut (index RTP) / 1e6 pour pouvoir l'identifier.
/// </summary>
public class SyncPlaybackTests
{
    private const int Sr = 44100;
    private const ulong ClockId = 0x00AABBCCDDEEFF01;
    private const long OffsetNs = 7_000_000_000; // maître = local + 7 s

    private static PtpClock ClockWithOffset()
    {
        var clock = new PtpClock();
        var from = new IPEndPoint(IPAddress.Loopback, 320);
        var now = MonotonicClock.NowNs;
        for (ushort seq = 0; seq < 6; seq++)
        {
            var rx = now - (6 - seq) * 125_000_000L;
            clock.Handle(Msg(0x0, seq, 0, twoStep: true), rx, from);
            clock.Handle(Msg(0x8, seq, rx + OffsetNs), rx, from); // transit nul
        }
        return clock;
    }

    private static byte[] Msg(byte type, ushort seq, long ts, bool twoStep = false)
    {
        var b = new byte[44];
        b[0] = type; b[1] = 2;
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(2), 44);
        if (twoStep) b[6] = 0x02;
        BinaryPrimitives.WriteUInt64BigEndian(b.AsSpan(20), ClockId);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(30), seq);
        PtpMessage.WriteTimestamp(b.AsSpan(34), ts);
        return b;
    }

    private static AudioPlayer PlayerWithAudio(PtpClock clock, uint firstRtp, int seconds)
    {
        var p = new AudioPlayer("t", Sr, 2, 0, autoStart: false, ptp: clock);
        for (var f = 0; f < seconds * Sr; f += 352)
        {
            var frame = new float[352 * 2];
            for (var i = 0; i < 352; i++) frame[i * 2] = frame[i * 2 + 1] = (f + i) / 1e6f;
            p.Enqueue((uint)(firstRtp + f), frame);
        }
        return p;
    }

    private static double RtpOf(float sample, uint firstRtp) => firstRtp + sample * 1e6;

    [Fact]
    public void Joue_l_echantillon_prevu_a_l_heure_dite()
    {
        using var clock = ClockWithOffset();
        const uint firstRtp = 1_000_000;
        var p = PlayerWithAudio(clock, firstRtp, 3);

        // L'échantillon rtp=firstRtp doit être entendu à l'heure maître M0.
        var localStart = MonotonicClock.NowNs + 1_000_000_000;
        var m0 = localStart + OffsetNs;
        p.SetAnchor(ClockId, firstRtp, m0);
        p.StartAt(firstRtp);

        // Le premier bloc sera entendu 0,5 s après l'heure d'ancre : il doit commencer à firstRtp + 22050.
        var buf = new float[441 * 2];
        p.Render(buf, 441, localStart + 500_000_000);
        Assert.Equal(firstRtp + 22050, RtpOf(buf[0], firstRtp), 1.0);
    }

    [Theory]
    [InlineData(100)]   // carte son 100 ppm trop rapide
    [InlineData(-100)]  // 100 ppm trop lente
    [InlineData(1000)]  // cas extrême
    public void Derive_de_la_carte_son_compensee(double ppm)
    {
        using var clock = ClockWithOffset();
        var p = PlayerWithAudio(clock, 0, 25);
        var localStart = MonotonicClock.NowNs;
        p.SetAnchor(ClockId, 0, localStart + OffsetNs);
        p.StartAt(0);

        // La carte son consomme 441 trames par bloc, mais ses blocs durent 10 ms × (1 − ppm) en temps réel.
        var buf = new float[441 * 2];
        var heard = (double)localStart;
        var maxErrMs = 0.0;
        for (var block = 0; block < 2000; block++) // 20 s
        {
            p.Render(buf, 441, (long)heard);
            if (block > 50)
            {
                var expectedRtp = (heard - localStart) * Sr / 1e9;
                var errMs = Math.Abs(buf[0] * 1e6 - expectedRtp) * 1000 / Sr;
                maxErrMs = Math.Max(maxErrMs, errMs);
            }
            heard += 441.0 / Sr * 1e9 * (1 - ppm * 1e-6);
        }
        Assert.True(maxErrMs < 1.0, $"écart max {maxErrMs:F3} ms");
        Assert.NotNull(p.LastSyncErrorMs);
    }

    /// <summary>
    /// L'iPhone renvoie parfois le morceau depuis son début quand le PC rejoint la lecture : silence tant que
    /// les blocs sont déjà passés, puis reprise au bon échantillon, sans recalage progressif.
    /// </summary>
    [Fact]
    public void Reprise_au_bon_endroit_apres_un_renvoi_depuis_le_debut()
    {
        using var clock = ClockWithOffset();
        var p = new AudioPlayer("t", Sr, 2, 0, autoStart: false, ptp: clock);
        const int joinAt = 60 * Sr; // on rejoint le morceau à 60 s
        var localStart = MonotonicClock.NowNs;
        p.SetAnchor(ClockId, joinAt, localStart + OffsetNs);
        p.StartAt(joinAt);

        var buf = new float[441 * 2];
        var sent = 0;
        double? firstErrMs = null;
        var sawCatchUp = false;
        for (var block = 0; block < 700 && firstErrMs is null; block++) // blocs de 10 ms
        {
            for (var k = 0; k < 14; k++, sent += 352) // ≈ 11 fois le temps réel
            {
                var frame = new float[352 * 2];
                for (var i = 0; i < 352; i++) frame[i * 2] = frame[i * 2 + 1] = (sent + i) / 1e6f;
                p.Enqueue((uint)sent, frame);
            }
            if (p.CatchUpSeconds is { } left) { sawCatchUp = true; Assert.InRange(left, 0, 60.1); }
            p.Render(buf, 441, localStart + block * 10_000_000L);
            if (buf[0] != 0) firstErrMs = (buf[0] * 1e6 - joinAt - block * 441) * 1000 / Sr;
        }
        Assert.True(sawCatchUp);
        Assert.NotNull(firstErrMs);
        Assert.InRange(firstErrMs.Value, -0.6, 0.6);
        Assert.Null(p.CatchUpSeconds);
    }

    /// <summary>Lecteur calé, tampon de 20 s : chaque trame vaut <paramref name="value"/> et porte un numéro de séquence.</summary>
    private static void Send(AudioPlayer p, uint rtp, int seq, int count, float value)
    {
        for (var i = 0; i < count; i++)
        {
            var frame = new float[352 * 2];
            Array.Fill(frame, value);
            p.Enqueue((uint)(rtp + i * 352), frame, (seq + i) & 0xFFFFFF);
        }
    }

    /// <summary>
    /// Remplacement de la suite (FLUSHBUFFERED avec flushFromSeq), comme le 25/12/2026 à 22:43:35 : l'app jetait
    /// tout et restait muette ~14 s. Ce qui précède doit être joué, puis la nouvelle suite, sans trou.
    /// </summary>
    [Theory]
    [InlineData(14_057_059)]
    [InlineData(0xFFFFFF - 300)] // le numéro de séquence reboucle dans l'intervalle
    public void Remplacement_de_la_suite_sans_silence(int fromSeq)
    {
        using var clock = ClockWithOffset();
        var p = new AudioPlayer("t", Sr, 2, 0, autoStart: false, ptp: clock);
        const uint start = 3_632_000_000;
        const int before = 400, replaced = 1000, unread = 200; // trames
        const uint fromTs = start + before * 352;
        var until = (fromSeq + replaced + unread) & 0xFFFFFF;
        Send(p, start, fromSeq - before, before, 0.1f);
        Send(p, fromTs, fromSeq, replaced, 0.2f);
        var t0 = MonotonicClock.NowNs;
        p.SetAnchor(ClockId, start, t0 + OffsetNs);
        p.StartAt(start);
        var buf = new float[441 * 2];
        for (var b = 0; b < 100; b++) p.Render(buf, 441, t0 + b * 10_000_000L);

        p.FlushSequences(fromSeq, until, (uint)(fromTs + (replaced + unread) * 352));
        Send(p, fromTs + replaced * 352, fromSeq + replaced, unread, 0.3f); // annulés, mais encore dans le tuyau
        Send(p, fromTs, until, 600, 0.4f);                                   // nouvelle suite

        var heard = new List<float>();
        for (var b = 100; b < 700; b++)
        {
            p.Render(buf, 441, t0 + b * 10_000_000L);
            for (var i = 0; i < 441; i++) heard.Add(buf[2 * i]);
        }
        Assert.DoesNotContain(0f, heard);
        Assert.Equal([0.1f, 0.4f], heard.Distinct());
        Assert.InRange(heard.IndexOf(0.4f) + 100 * 441, before * 352 - 30, before * 352 + 30);
    }

    /// <summary>Changement de morceau : le début du nouveau, reçu avant l'ancre, ne doit pas être jeté.</summary>
    [Fact]
    public void Changement_de_morceau_garde_le_debut_du_nouveau()
    {
        using var clock = ClockWithOffset();
        var p = new AudioPlayer("t", Sr, 2, 0, autoStart: false, ptp: clock);
        var t0 = MonotonicClock.NowNs;
        Send(p, 3_634_000_000, 14_064_000, 1000, 0.1f);
        p.SetAnchor(ClockId, 3_634_000_000, t0 + OffsetNs);
        p.StartAt(3_634_000_000);
        var buf = new float[441 * 2];
        p.Render(buf, 441, t0);
        Assert.Equal(0.1f, buf[0]);

        p.Pause();
        p.FlushSequences(null, 14_069_397, 3_639_243_738);
        Send(p, 3_634_352_000, 14_065_000, 50, 0.3f);  // ancien morceau, annulé
        Send(p, 1_983_100_000, 14_069_397, 500, 0.4f); // nouveau morceau, avant son ancre
        var t1 = t0 + 1_000_000_000;
        p.SetAnchor(ClockId, 1_983_100_000, t1 + OffsetNs);
        p.StartAt(1_983_100_000);
        p.Render(buf, 441, t1);
        Assert.Equal(0.4f, buf[0]);
    }

    [Fact]
    public void Gros_ecart_recale_immediatement()
    {
        using var clock = ClockWithOffset();
        var p = PlayerWithAudio(clock, 0, 5);
        var localStart = MonotonicClock.NowNs;
        p.SetAnchor(ClockId, 0, localStart + OffsetNs);
        p.StartAt(0);
        var buf = new float[441 * 2];
        p.Render(buf, 441, localStart);

        // Saut de 200 ms dans l'heure d'écoute (sortie bloquée un moment) : on doit sauter de l'audio.
        p.Render(buf, 441, localStart + 210_000_000);
        Assert.Equal(0.21 * Sr, buf[0] * 1e6, 2.0);
    }

    [Fact]
    public void FLUSH_apres_l_ancre_garde_la_synchro_des_le_premier_bloc()
    {
        // Premier lancement : SETRATEANCHORTIME puis FLUSH, puis les paquets arrivent (démarrage auto).
        using var clock = ClockWithOffset();
        const uint firstRtp = 4_000_000_000; // proche du rebouclage 32 bits
        var p = new AudioPlayer("t", Sr, 2, 0.35, autoStart: true, ptp: clock);
        var localStart = MonotonicClock.NowNs + 1_000_000_000;
        p.SetAnchor(ClockId, firstRtp, localStart + OffsetNs);
        p.Clear(); // FLUSH
        for (var f = 0; f < 2 * Sr; f += 352)
        {
            var frame = new float[352 * 2];
            for (var i = 0; i < 352; i++) frame[i * 2] = frame[i * 2 + 1] = (f + i) / 1e6f;
            p.Enqueue(unchecked((uint)(firstRtp + f)), frame);
        }
        Assert.True(p.IsPlaying);

        var buf = new float[441 * 2];
        p.Render(buf, 441, localStart + 500_000_000);
        Assert.Equal(22050, buf[0] * 1e6, 1.0); // calé sur l'ancre, pas sur le début du tampon
        Assert.NotNull(p.LastSyncErrorMs);
    }

    [Fact]
    public void Avec_PTP_le_demarrage_attend_l_ancre()
    {
        using var clock = ClockWithOffset();
        var p = new AudioPlayer("t", Sr, 2, 0.35, autoStart: true, ptp: clock);
        var frame = new float[352 * 2];
        for (var f = 0; f < Sr; f += 352) p.Enqueue((uint)f, frame); // 1 s sans ancre
        Assert.False(p.IsPlaying);
        for (var f = Sr; f < 2 * Sr; f += 352) p.Enqueue((uint)f, frame); // au-delà de 1,5 s : repli
        Assert.True(p.IsPlaying);
    }

    [Fact]
    public void Changement_de_sortie_recale_un_petit_ecart_en_moins_d_une_demi_seconde()
    {
        using var clock = ClockWithOffset();
        var p = PlayerWithAudio(clock, 0, 5);
        var start = MonotonicClock.NowNs;
        p.SetAnchor(ClockId, 0, start + OffsetNs);
        p.StartAt(0);
        var buf = new float[441 * 2];
        p.Render(buf, 441, start);

        p.Resync();
        // Premier bloc horodaté 10 ms trop tôt par la nouvelle sortie, puis horodatage juste.
        p.Render(buf, 441, start + 990_000_000);
        for (var i = 1; i < 50; i++) p.Render(buf, 441, start + 1_000_000_000 + i * 10_000_000L);
        Assert.Equal(1.49 * Sr, buf[0] * 1e6, 45.0); // < 1 ms
    }

    [Fact]
    public void Sans_horloge_PTP_retombe_sur_la_lecture_locale()
    {
        using var empty = new PtpClock();
        var p = PlayerWithAudio(empty, 0, 1);
        p.SetAnchor(0x1234, 0, 0);
        p.StartAt(0);
        var buf = new float[441 * 2];
        p.Render(buf, 441, MonotonicClock.NowNs);
        p.Render(buf, 441, MonotonicClock.NowNs);
        Assert.Equal(441, buf[0] * 1e6, 0.5); // lecture continue depuis le début
    }
}
