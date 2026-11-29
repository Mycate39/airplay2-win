using AirPlay2Win.Core.Logging;
using Microsoft.Win32;

namespace AirPlay2Win.App;

/// <summary>
/// Démarrage avec Windows via HKCU\Software\Microsoft\Windows\CurrentVersion\Run
/// (propre à l'utilisateur, sans droits administrateur). Activé ou désactivé uniquement par la case
/// de l'utilisateur ; au lancement, le chemin est seulement corrigé si l'exe a été déplacé.
/// </summary>
public static class StartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "AirPlay2Win";

    private static string ExePath => Environment.ProcessPath ?? throw new InvalidOperationException("Chemin de l'exécutable inconnu");

    public static bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is string v && v.Contains(ExePath, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Si le démarrage automatique est activé mais pointe vers un exe qui n'existe plus (dossier déplacé),
    /// le fait pointer vers l'exe actuel. Une entrée vers un autre exe encore présent n'est pas touchée.
    /// </summary>
    public static void RepairIfMoved()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
        if (key?.GetValue(ValueName) is not string v) return;
        var registered = v.Trim().Trim('"');
        if (string.Equals(registered, ExePath, StringComparison.OrdinalIgnoreCase) || System.IO.File.Exists(registered)) return;
        key.SetValue(ValueName, $"\"{ExePath}\"");
        Log.Info("app", $"Démarrage avec Windows : chemin mis à jour ({registered} → {ExePath})");
    }

    public static void Set(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled) key.SetValue(ValueName, $"\"{ExePath}\"");
        else key.DeleteValue(ValueName, throwOnMissingValue: false);
    }
}
