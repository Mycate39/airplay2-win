using Microsoft.Win32;

namespace AirPlay2Win.App;

/// <summary>
/// Démarrage avec Windows via HKCU\Software\Microsoft\Windows\CurrentVersion\Run
/// (propre à l'utilisateur, sans droits administrateur). Modifié uniquement quand l'utilisateur coche la case.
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

    public static void Set(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled) key.SetValue(ValueName, $"\"{ExePath}\"");
        else key.DeleteValue(ValueName, throwOnMissingValue: false);
    }
}
