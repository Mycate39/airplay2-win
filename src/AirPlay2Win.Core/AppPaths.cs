namespace AirPlay2Win.Core;

public static class AppPaths
{
    /// <summary>%LOCALAPPDATA%\AirPlay2Win (surchargeable par la variable AIRPLAY2WIN_DATA, utile pour les tests).</summary>
    public static string DataDirectory { get; } =
        Environment.GetEnvironmentVariable("AIRPLAY2WIN_DATA") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AirPlay2Win");
}
