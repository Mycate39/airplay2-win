using AirPlay2Win.Core.Audio;

namespace AirPlay2Win.Tests;

public class AudioPipelineTests
{
    private static readonly Dictionary<string, string> V = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Vectors", "homekit_pairing.txt"))
        .Where(l => l.Length > 0 && !l.StartsWith('#'))
        .Select(l => l.Split(' ', 2))
        .ToDictionary(p => p[0], p => p[1].Trim());

    [Fact]
    public void Dechiffre_un_paquet_audio_produit_par_Python()
    {
        using var d = new AudioPacketDecryptor(Convert.FromHexString(V["AUDIO_SHK"]));
        var p = d.Decrypt(Convert.FromHexString(V["AUDIO_PACKET"]));
        Assert.NotNull(p);
        Assert.Equal((ushort)1234, p.Value.Sequence);
        Assert.Equal(0x00ABCDEFu, p.Value.Timestamp);
        Assert.Equal(0x11223344u, p.Value.Ssrc);
        Assert.Equal(0x60, p.Value.PayloadType);
        Assert.Equal(Convert.FromHexString(V["AUDIO_PAYLOAD"]), p.Value.Payload);
    }

    [Fact]
    public void Paquet_altere_ou_trop_court_rejete()
    {
        using var d = new AudioPacketDecryptor(Convert.FromHexString(V["AUDIO_SHK"]));
        var packet = Convert.FromHexString(V["AUDIO_PACKET"]);
        packet[6] ^= 1; // l'AAD (horodatage) est authentifiée
        Assert.Null(d.Decrypt(packet));
        Assert.Null(d.Decrypt(new byte[30]));
    }

    private static float[] Frame(int frames, float value) => Enumerable.Repeat(value, frames * 2).ToArray();

    private static float[] Pull(AudioPlayer p, int frames)
    {
        var buf = new float[frames * 2];
        p.Read(buf, 0, buf.Length);
        return buf;
    }

    [Fact]
    public void Lecteur_attend_le_seuil_puis_joue_dans_l_ordre()
    {
        var p = new AudioPlayer("t", 1000, 2, startThresholdSeconds: 0.03, autoStart: true); // 30 trames
        p.Enqueue(110, Frame(10, 0.2f)); // hors ordre
        p.Enqueue(100, Frame(10, 0.1f));
        Assert.All(Pull(p, 5), s => Assert.Equal(0f, s)); // pas encore démarré
        p.Enqueue(120, Frame(10, 0.3f));

        var out1 = Pull(p, 30);
        Assert.Equal(0.1f, out1[0]);
        Assert.Equal(0.2f, out1[20]);
        Assert.Equal(0.3f, out1[59]);
    }

    [Fact]
    public void Paquet_perdu_remplace_par_du_silence_sans_decaler()
    {
        var p = new AudioPlayer("t", 1000, 2, 0, autoStart: false);
        p.Enqueue(0, Frame(10, 0.5f));
        p.Enqueue(20, Frame(10, 0.7f)); // 10..19 manquant
        p.StartAt(0);
        var o = Pull(p, 30);
        Assert.Equal(0.5f, o[0]);
        Assert.Equal(0f, o[10 * 2]);
        Assert.Equal(0.7f, o[20 * 2]);
    }

    [Fact]
    public void StartAt_saute_l_audio_anterieur_et_flush()
    {
        var p = new AudioPlayer("t", 1000, 2, 0, autoStart: false);
        p.Enqueue(0, Frame(10, 0.1f));
        p.Enqueue(10, Frame(10, 0.2f));
        p.Enqueue(20, Frame(10, 0.3f));
        p.StartAt(15);
        var o = Pull(p, 5);
        Assert.Equal(0.2f, o[0]);
        p.FlushUntil(30);
        Assert.Equal(0, p.BufferedSeconds);
        p.Pause();
        Assert.All(Pull(p, 5), s => Assert.Equal(0f, s));
    }

    [Fact]
    public void Limiteur_doux_lineaire_sous_le_coude_et_borne_au_dessus()
    {
        Assert.Equal(0.5f, AudioPlayer.SoftLimit(0.5f));
        Assert.Equal(-0.8f, AudioPlayer.SoftLimit(-0.8f));
        Assert.InRange(AudioPlayer.SoftLimit(1.0f), 0.9f, 0.999f);
        Assert.InRange(AudioPlayer.SoftLimit(3.0f), 0.99f, 1f);
        Assert.Equal(-AudioPlayer.SoftLimit(2.0f), AudioPlayer.SoftLimit(-2.0f));
        // monotone : un signal plus fort ne sort jamais plus faible
        var prev = 0f;
        for (var x = 0f; x <= 4f; x += 0.01f)
        {
            var y = AudioPlayer.SoftLimit(x);
            Assert.True(y >= prev);
            prev = y;
        }
    }

    [Fact]
    public void Volume_AirPlay_vers_gain()
    {
        Assert.Equal(1f, AudioPlayer.GainFromAirPlayVolume(0), 3);
        Assert.Equal(0f, AudioPlayer.GainFromAirPlayVolume(-144));
        Assert.Equal((float)Math.Pow(10, -30 / 20.0), AudioPlayer.GainFromAirPlayVolume(-30), 4);
        Assert.Equal((float)Math.Pow(10, -15 / 20.0), AudioPlayer.GainFromAirPlayVolume(-15), 4); // ≈ 0,18
        Assert.Equal((float)Math.Pow(10, -10 / 20.0), AudioPlayer.GainFromAirPlayVolume(-15, 20), 4);
        Assert.Equal(1f, AudioPlayer.GainFromAirPlayVolume(-20, 0)); // volume ignoré

        var p = new AudioPlayer("t", 1000, 2, 0, autoStart: false);
        p.SetVolume(-144);
        p.Enqueue(0, Frame(10, 0.5f));
        p.StartAt(0);
        Assert.All(Pull(p, 10), s => Assert.Equal(0f, s));
    }

    [Fact]
    public void Rebouclage_de_l_horodatage_RTP_32_bits()
    {
        var p = new AudioPlayer("t", 1000, 2, 0, autoStart: false);
        p.Enqueue(uint.MaxValue - 4, Frame(5, 0.1f));
        p.Enqueue(0, Frame(5, 0.2f)); // suite logique après le rebouclage
        p.StartAt(uint.MaxValue - 4);
        var o = Pull(p, 10);
        Assert.Equal(0.1f, o[0]);
        Assert.Equal(0.2f, o[5 * 2]);
    }
}
