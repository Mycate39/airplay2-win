using System.Diagnostics;

namespace AirPlay2Win.Core.Timing;

/// <summary>
/// Horloge locale monotone en nanosecondes, basée sur QueryPerformanceCounter (Stopwatch).
/// C'est la même base de temps que les positions renvoyées par WASAPI (IAudioClock::GetPosition),
/// ce qui permet de relier directement l'heure PTP à l'instant où un échantillon sort.
/// </summary>
public static class MonotonicClock
{
    private static readonly long Frequency = Stopwatch.Frequency;

    public static long NowNs => TicksToNs(Stopwatch.GetTimestamp());

    public static long TicksToNs(long qpcTicks) => (long)((Int128)qpcTicks * 1_000_000_000 / Frequency);

    /// <summary>Convertit une valeur QPC exprimée en unités de 100 ns (format WASAPI) en ns.</summary>
    public static long Qpc100nsToNs(ulong qpc100ns) => (long)qpc100ns * 100;
}
