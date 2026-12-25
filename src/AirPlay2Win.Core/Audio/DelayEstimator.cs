using System.Numerics;

namespace AirPlay2Win.Core.Audio;

/// <summary>
/// Morceau de son mono daté : l'échantillon n est entendu à (base + n / fréquence). La base est la médiane
/// des horodatages des blocs, ce qui élimine leur gigue.
/// </summary>
public sealed class TimedAudio(int sampleRate)
{
    private readonly record struct Block(long Start, float[] Mono, double BaseNs);
    private readonly Queue<Block> _blocks = new();
    private long _frames;

    /// <summary>Durée conservée ; les blocs plus anciens sont oubliés.</summary>
    public double MaxSeconds { get; init; } = double.PositiveInfinity;

    public void Add(ReadOnlySpan<float> interleaved, int channels, long startFrame, long timeNs)
    {
        var n = interleaved.Length / channels;
        if (n == 0) return;
        var mono = new float[n];
        for (var i = 0; i < n; i++)
        {
            var sum = 0f;
            for (var c = 0; c < channels; c++) sum += interleaved[i * channels + c];
            mono[i] = sum / channels;
        }
        _blocks.Enqueue(new Block(startFrame, mono, timeNs - startFrame * 1e9 / sampleRate));
        _frames += n;
        while (_blocks.Count > 1 && _frames > MaxSeconds * sampleRate) _frames -= _blocks.Dequeue().Mono.Length;
    }

    public TimedAudio Snapshot()
    {
        var copy = new TimedAudio(sampleRate);
        foreach (var b in _blocks) copy._blocks.Enqueue(b);
        copy._frames = _frames;
        return copy;
    }

    /// <summary>Ramène le son sur une grille commune (moyenne par case) à partir de l'instant <paramref name="startNs"/>.</summary>
    public float[] ToGrid(long startNs, int gridRate, int length)
    {
        var grid = new float[length];
        if (_blocks.Count == 0) return grid;
        var bases = _blocks.Select(b => b.BaseNs).Order().ToArray();
        var offset = (bases[bases.Length / 2] - startNs) * 1e-9 * gridRate;
        var step = (double)gridRate / sampleRate;
        var counts = new int[length];
        foreach (var b in _blocks)
            for (var i = 0; i < b.Mono.Length; i++)
            {
                var idx = (long)Math.Floor(offset + (b.Start + i) * step);
                if (idx < 0 || idx >= length) continue;
                grid[idx] += b.Mono[i];
                counts[idx]++;
            }
        for (var i = 0; i < length; i++) if (counts[i] > 1) grid[i] /= counts[i];
        return grid;
    }
}

/// <summary>Retard d'un signal par rapport à un autre, par corrélation croisée à phase seule (GCC-PHAT).</summary>
public static class DelayEstimator
{
    public const int GridRate = 8000;
    public const int GridLength = 32768; // ≈ 4,1 s, puissance de 2
    private const double LowHz = 150, HighHz = 3500;

    /// <param name="Confidence">Hauteur du pic rapportée au bruit de la corrélation : ≈ 4 sans rapport entre les signaux.</param>
    public readonly record struct Result(double DelayMs, double Confidence);

    /// <summary>Renvoie null si l'un des signaux est (presque) silencieux.</summary>
    public static Result? Estimate(float[] reference, float[] captured, double minMs, double maxMs)
    {
        var n = reference.Length;
        if (captured.Length != n || !BitOperations.IsPow2(n)) throw new ArgumentException("Longueurs égales et puissance de 2 attendues");
        if (IsSilent(reference) || IsSilent(captured)) return null;

        var a = Windowed(reference);
        var b = Windowed(captured);
        Fft(a, inverse: false);
        Fft(b, inverse: false);
        for (var k = 0; k < n; k++)
        {
            var hz = (double)Math.Min(k, n - k) * GridRate / n;
            var cross = Complex.Conjugate(a[k]) * b[k];
            var mag = cross.Magnitude;
            a[k] = hz is < LowHz or > HighHz || mag == 0 ? Complex.Zero : cross / mag;
        }
        Fft(a, inverse: true);

        double sumSq = 0;
        for (var i = 0; i < n; i++) sumSq += a[i].Real * a[i].Real;
        var best = 0;
        var peak = -1.0;
        for (var lag = (int)(minMs * GridRate / 1000); lag <= (int)(maxMs * GridRate / 1000); lag++)
        {
            var v = Math.Abs(a[(lag + n) % n].Real);
            if (v > peak) (peak, best) = (v, lag);
        }
        var noise = Math.Sqrt((sumSq - peak * peak) / (n - 1));
        return new Result(best * 1000.0 / GridRate, noise > 0 ? peak / noise : double.PositiveInfinity);
    }

    /// <summary>
    /// Fenêtre de Hann : sans elle, les bords de l'extrait forment un « clic » au même endroit dans les deux
    /// signaux, d'où un faux pic très net à 0 ms quand la musique est douce.
    /// </summary>
    private static Complex[] Windowed(float[] x)
    {
        var y = new Complex[x.Length];
        for (var i = 0; i < x.Length; i++) y[i] = x[i] * (0.5 - 0.5 * Math.Cos(2 * Math.PI * (i + 0.5) / x.Length));
        return y;
    }

    private static bool IsSilent(float[] x)
    {
        double sum = 0;
        foreach (var v in x) sum += (double)v * v;
        return Math.Sqrt(sum / x.Length) < 1e-5; // -100 dB
    }

    private static void Fft(Complex[] x, bool inverse)
    {
        var n = x.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            var bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) (x[i], x[j]) = (x[j], x[i]);
        }
        for (var len = 2; len <= n; len <<= 1)
        {
            var half = len / 2;
            var tw = new Complex[half];
            for (var k = 0; k < half; k++) tw[k] = Complex.FromPolarCoordinates(1, (inverse ? 2 : -2) * Math.PI * k / len);
            for (var i = 0; i < n; i += len)
                for (var k = 0; k < half; k++)
                {
                    var u = x[i + k];
                    var v = x[i + k + half] * tw[k];
                    x[i + k] = u + v;
                    x[i + k + half] = u - v;
                }
        }
    }
}
