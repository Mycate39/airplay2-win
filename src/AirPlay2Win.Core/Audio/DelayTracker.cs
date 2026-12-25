namespace AirPlay2Win.Core.Audio;

/// <summary>
/// Décide quand une mesure de retard doit être appliquée : seulement si le pic est net, et confirmé par une
/// deuxième mesure concordante. Un passage musical ambigu ne peut donc pas faire sauter le son.
/// </summary>
public sealed class DelayTracker(double initialMs = 0)
{
    /// <summary>
    /// Mesuré sur la vraie chaîne : 97 à 138 avec de la musique, 10 à 15 sur une nappe très douce (imprécis de
    /// quelques ms), 4 à 5 sans rapport entre les signaux.
    /// </summary>
    public const double MinConfidence = 30;
    private const double AgreementMs = 2, DeadBandMs = 1;

    private double? _candidate;

    public double CurrentMs { get; private set; } = initialMs;

    /// <summary>Vrai une fois qu'au moins une mesure fiable a confirmé ou corrigé la valeur.</summary>
    public bool Confirmed { get; private set; }

    /// <summary>Vrai si une mesure attend d'être confirmée (refaire une mesure sans tarder).</summary>
    public bool Pending => _candidate is not null;

    /// <returns>true si <see cref="CurrentMs"/> vient de changer.</returns>
    public bool Feed(DelayEstimator.Result? measure)
    {
        if (measure is not { } m || m.Confidence < MinConfidence) return false;
        if (Math.Abs(m.DelayMs - CurrentMs) <= DeadBandMs)
        {
            _candidate = null;
            Confirmed = true;
            return false;
        }
        if (_candidate is { } c && Math.Abs(m.DelayMs - c) <= AgreementMs)
        {
            CurrentMs = (m.DelayMs + c) / 2;
            _candidate = null;
            Confirmed = true;
            return true;
        }
        _candidate = m.DelayMs;
        return false;
    }
}
