using AirPlay2Win.Core.Audio;

namespace AirPlay2Win.Tests;

/// <summary>Décodage de vrais paquets produits par ffmpeg (sinus 440 Hz), via les MFT de Windows.</summary>
public class AudioDecoderTests
{
    private static (byte[] Extra, List<byte[]> Packets) Load(string file)
    {
        var lines = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Vectors", file)).Where(l => !l.StartsWith('#')).ToList();
        var extra = Convert.FromHexString(lines.First(l => l.StartsWith("EXTRADATA")).Split(' ', 2)[1].Trim());
        var packets = lines.Where(l => l.StartsWith("PACKET")).Select(l => Convert.FromHexString(l.Split(' ', 2)[1].Trim())).ToList();
        return (extra, packets);
    }

    /// <summary>Fréquence dominante estimée par passages à zéro sur le canal gauche.</summary>
    private static double ZeroCrossingFrequency(float[] interleaved, int channels, int sampleRate)
    {
        var crossings = 0;
        var n = interleaved.Length / channels;
        for (var i = 1; i < n; i++)
            if ((interleaved[(i - 1) * channels] < 0) != (interleaved[i * channels] < 0)) crossings++;
        return crossings / 2.0 / (n / (double)sampleRate);
    }

    [Fact]
    public void Alac_cookie_AirPlay_352()
    {
        var c = MfAudioDecoder.AlacConfig();
        Assert.Equal(Convert.FromHexString("00000160001028" + "0a0e0200ff" + "00000000" + "00000000" + "0000ac44"), c);
    }

    [Fact]
    public void Aac_audio_specific_config()
    {
        Assert.Equal(new byte[] { 0x12, 0x10 }, MfAudioDecoder.AacLcConfig(44100, 2));
        Assert.Equal(new byte[] { 0x11, 0x90 }, MfAudioDecoder.AacLcConfig(48000, 2));
    }

    [MediaFoundationFact]
    public void Alac_decode_un_sinus_440Hz()
    {
        var (extra, packets) = Load("alac_352_sine440.txt");
        using var dec = MfAudioDecoder.CreateAlac(extra); // atome « alac » de 36 octets
        var pcm = new List<float>();
        foreach (var p in packets) pcm.AddRange(dec.Decode(p, 4096));

        Assert.InRange(pcm.Count / 2, 20000, 24000); // ~0,5 s
        var f = ZeroCrossingFrequency(pcm.ToArray(), 2, 44100);
        Assert.InRange(f, 430, 450);
        Assert.InRange(pcm.Max(), 0.05f, 1.0f);
    }

    [MediaFoundationFact]
    public void Aac_decode_un_sinus_440Hz()
    {
        var (extra, packets) = Load("aac_lc_sine440.txt");
        using var dec = MfAudioDecoder.CreateAac(extra[..2], 44100, 2);
        var pcm = new List<float>();
        foreach (var p in packets) pcm.AddRange(dec.Decode(p, 1024));

        Assert.InRange(pcm.Count / 2, 18000, 24500);
        var f = ZeroCrossingFrequency(pcm.Skip(2048 * 2).ToArray(), 2, 44100); // on saute l'amorçage
        Assert.InRange(f, 430, 450);
    }

    [MediaFoundationTheory]
    [InlineData(0)]  // paquet vide, envoyé par l'iPhone autour d'un FLUSHBUFFERED
    [InlineData(40)] // paquet corrompu
    public void Aac_un_paquet_vide_ou_corrompu_ne_bloque_pas_la_suite(int badLength)
    {
        var (extra, packets) = Load("aac_lc_sine440.txt");
        using var dec = MfAudioDecoder.CreateAac(extra[..2], 44100, 2);
        var bad = Enumerable.Repeat((byte)0xFF, badLength).ToArray();
        try { Assert.Empty(dec.Decode(bad, 1024)); }
        catch (System.Runtime.InteropServices.COMException) when (badLength > 0) { }

        var pcm = new List<float>();
        foreach (var p in packets) pcm.AddRange(dec.Decode(p, 1024));
        Assert.InRange(pcm.Count / 2, 18000, 24500);
        Assert.InRange(ZeroCrossingFrequency(pcm.Skip(2048 * 2).ToArray(), 2, 44100), 430, 450);
    }

    [MediaFoundationFact]
    public void Decodeurs_creables_avec_la_config_AirPlay()
    {
        using var alac = MfAudioDecoder.CreateAlac(MfAudioDecoder.AlacConfig());
        using var aac = MfAudioDecoder.CreateAac(MfAudioDecoder.AacLcConfig(44100, 2), 44100, 2);
        Assert.Equal(44100, alac.SampleRate);
        Assert.Equal(2, aac.Channels);
    }
}
