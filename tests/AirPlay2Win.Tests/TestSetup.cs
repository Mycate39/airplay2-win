using System.Runtime.CompilerServices;

namespace AirPlay2Win.Tests;

internal static class TestSetup
{
    /// <summary>
    /// Avant tout autre code : journaux, identité et réglages des tests vont dans un dossier temporaire,
    /// jamais dans %LOCALAPPDATA%\AirPlay2Win de l'utilisateur.
    /// </summary>
    [ModuleInitializer]
    internal static void Init()
    {
        var dir = Path.Combine(Path.GetTempPath(), "AirPlay2Win.Tests");
        Directory.CreateDirectory(dir);
        Environment.SetEnvironmentVariable("AIRPLAY2WIN_DATA", dir);
    }
}
