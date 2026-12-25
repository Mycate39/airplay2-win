using AirPlay2Win.Core.Audio;
using AirPlay2Win.Core.Config;

namespace AirPlay2Win.Tests;

public class OutputDelayTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private const long Start = 5_000_000_000;

    /// <summary>Musique synthétique : accords tenus + percussion régulière (120 bpm), donc très répétitive.</summary>
    private static float[] Music(int rate, double seconds, int seed)
    {
        var r = new Random(seed);
        var x = new float[(int)(rate * seconds)];
        for (var i = 0; i < x.Length; i++)
        {
            var t = (double)i / rate;
            var chord = Math.Floor(t) % 2 == 0 ? 220.0 : 261.63;
            var beat = t % 0.5;
            x[i] = (float)(0.1 * Math.Sin(2 * Math.PI * chord * t) + 0.08 * Math.Sin(2 * Math.PI * chord * 1.5 * t)
                           + 0.15 * Math.Exp(-beat * 40) * (r.NextDouble() * 2 - 1));
        }
        return x;
    }

    private static float[] Grid(float[] mono, int rate, double delayMs, float gain = 1, float noise = 0, int seed = 9)
    {
        var r = new Random(seed);
        var jitter = new Random(3);
        var a = new TimedAudio(rate);
        for (var i = 0; i + 480 <= mono.Length; i += 480)
        {
            var block = new float[960];
            for (var k = 0; k < 480; k++) block[2 * k] = block[2 * k + 1] = mono[i + k] * gain + noise * (float)(r.NextDouble() * 2 - 1);
            // horodatages bruités de ±1 ms, comme ceux de Windows
            a.Add(block, 2, i, Start + (long)(i * 1e9 / rate + delayMs * 1e6 + (jitter.NextDouble() * 2 - 1) * 1e6));
        }
        return a.ToGrid(Start, DelayEstimator.GridRate, DelayEstimator.GridLength);
    }

    [Theory]
    [InlineData(0, 48000)]
    [InlineData(171.5, 48000)]
    [InlineData(600, 48000)]
    [InlineData(93.25, 44100)]
    public void Retard_retrouve_malgre_volume_et_autre_son(double delayMs, int rate)
    {
        var music = Music(rate, 5, 1);
        var e = DelayEstimator.Estimate(Grid(music, rate, 0), Grid(music, rate, delayMs, gain: -0.05f, noise: 0.002f), -50, 800);
        Assert.NotNull(e);
        Assert.InRange(e.Value.DelayMs, delayMs - 0.6, delayMs + 0.6);
        Assert.True(e.Value.Confidence > DelayTracker.MinConfidence, $"netteté {e.Value.Confidence:F1}");
    }

    /// <summary>Nappe douce sans aucune attaque : notes tenues qui s'enchaînent en fondu, avec un léger vibrato.</summary>
    private static float[] Pad(int rate, double seconds, int seed)
    {
        var r = new Random(seed);
        var x = new float[(int)(rate * seconds)];
        for (var note = 0; note < 14; note++)
        {
            double f = 160 * Math.Pow(2, r.Next(0, 30) / 12.0), centre = r.NextDouble() * seconds, width = 0.5 + r.NextDouble(), ph = r.NextDouble() * 6;
            for (var i = 0; i < x.Length; i++)
            {
                var t = (double)i / rate;
                var env = Math.Exp(-(t - centre) * (t - centre) / (2 * width * width));
                x[i] += (float)(0.05 * env * Math.Sin(2 * Math.PI * f * t + ph + 1.5 * Math.Sin(2 * Math.PI * 5 * t)));
            }
        }
        return x;
    }

    /// <summary>
    /// Constaté le 25/12/2026 : sur un morceau calme, les bords de l'extrait (présents au même endroit dans les
    /// deux signaux) donnaient un faux pic très net à 0,0 ms, et l'app retirait 168 ms de compensation.
    /// </summary>
    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)] [InlineData(5)] [InlineData(6)]
    public void Musique_douce_jamais_de_faux_zero(int seed)
    {
        var pad = Pad(48000, 5, seed);
        var e = DelayEstimator.Estimate(Grid(pad, 48000, 0, gain: 0.034f), Grid(pad, 48000, 168.4, gain: 0.03f, noise: 1e-6f), -50, 800);
        Assert.NotNull(e);
        output.WriteLine($"graine {seed} : {e.Value.DelayMs:F1} ms, netteté {e.Value.Confidence:F1}");
        // Pas de mesure nette est acceptable ; une mesure nette mais fausse ne l'est pas.
        if (e.Value.Confidence >= DelayTracker.MinConfidence) Assert.InRange(e.Value.DelayMs, 167.4, 169.4);
    }

    [Fact]
    public void Sons_sans_rapport_ou_silence_ne_donnent_pas_de_mesure()
    {
        var noise = new Random(5);
        var other = Enumerable.Range(0, 48000 * 5).Select(_ => (float)(noise.NextDouble() - 0.5)).ToArray();
        var a = Grid(Music(48000, 5, 1), 48000, 0);
        Assert.True(DelayEstimator.Estimate(a, Grid(other, 48000, 0), -50, 800)!.Value.Confidence < DelayTracker.MinConfidence);
        Assert.Null(DelayEstimator.Estimate(a, new float[DelayEstimator.GridLength], -50, 800));
    }

    [Fact]
    public void Une_mesure_isolee_ne_change_rien()
    {
        var t = new DelayTracker(170);
        Assert.False(t.Feed(null));
        Assert.False(t.Feed(new(500, 5)));      // pas nette
        Assert.False(t.Feed(new(300, 50)));     // nette mais isolée
        Assert.True(t.Pending);
        Assert.False(t.Feed(new(170.5, 50)));   // la valeur en place est confirmée
        Assert.False(t.Pending);
        Assert.Equal(170, t.CurrentMs);
        Assert.False(t.Feed(new(177, 50)));
        Assert.True(t.Feed(new(178, 50)));
        Assert.Equal(177.5, t.CurrentMs);
    }

    [Theory]
    [InlineData(@"{1}.ROOT\MEDIA\0002", true)]
    [InlineData(@"{1}.HDAUDIO\FUNC_01&VEN_10DE&DEV_00A6", false)]
    [InlineData(@"{1}.USB\VID_1038&PID_2202", false)]
    public void Sorties_virtuelles_reconnues(string path, bool expected) => Assert.Equal(expected, OutputDelayMonitor.IsVirtualPath(path));

    [Theory]
    [InlineData("{\"OutputLatencyMs\": 75}", false, 75)]   // ancien réglage fait à l'oreille : conservé
    [InlineData("{\"Name\": \"PC\"}", true, 0)]
    [InlineData("{\"OutputLatencyMs\": 75, \"AutoLatency\": true, \"AutoLatencyTrimMs\": 20}", true, 20)]
    public void Ancien_decalage_conserve(string json, bool auto, double manual)
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, json);
            var s = SettingsStore.Load(path);
            Assert.Equal(auto, s.AutoLatency);
            Assert.Equal(manual, s.ManualLatencyMs);
        }
        finally { File.Delete(path); }
    }
}
