using AirPlay2Win.Core.Audio;

namespace AirPlay2Win.Tests;

/// <summary>
/// Test ignoré si les décodeurs Media Foundation de Windows sont absents
/// (par exemple sur certaines images Windows Server de l'intégration continue).
/// </summary>
public sealed class MediaFoundationFactAttribute : FactAttribute
{
    internal static readonly Lazy<string?> Unavailable = new(() =>
    {
        try
        {
            using (MfAudioDecoder.CreateAlac(MfAudioDecoder.AlacConfig())) { }
            using (MfAudioDecoder.CreateAac(MfAudioDecoder.AacLcConfig(44100, 2), 44100, 2)) { }
            return null;
        }
        catch (Exception ex)
        {
            return $"Décodeurs Media Foundation indisponibles sur cette machine : {ex.Message}";
        }
    });

    public MediaFoundationFactAttribute()
    {
        if (Unavailable.Value is { } reason) Skip = reason;
    }
}

/// <summary>Équivalent de <see cref="MediaFoundationFactAttribute"/> pour les tests paramétrés.</summary>
public sealed class MediaFoundationTheoryAttribute : TheoryAttribute
{
    public MediaFoundationTheoryAttribute() => Skip = MediaFoundationFactAttribute.Unavailable.Value;
}
