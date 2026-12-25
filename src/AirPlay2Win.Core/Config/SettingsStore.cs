using System.Text.Json;
using AirPlay2Win.Core.Logging;

namespace AirPlay2Win.Core.Config;

/// <summary>Lecture/écriture des réglages dans %LOCALAPPDATA%\AirPlay2Win\settings.json.</summary>
public static class SettingsStore
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static string DefaultPath => Path.Combine(AppPaths.DataDirectory, "settings.json");

    public static ReceiverSettings Load(string? path = null)
    {
        path ??= DefaultPath;
        try
        {
            if (File.Exists(path) && File.ReadAllText(path) is var json
                && JsonSerializer.Deserialize<ReceiverSettings>(json, Options) is { } s)
            {
                // Réglages d'avant le calage automatique : un décalage déjà réglé à l'oreille reste en vigueur.
                if (s.OutputLatencyMs != 0 && !json.Contains($"\"{nameof(ReceiverSettings.AutoLatency)}\"")) s.AutoLatency = false;
                if (string.IsNullOrWhiteSpace(s.Name)) s.Name = Environment.MachineName;
                return s;
            }
        }
        catch (Exception ex)
        {
            Log.Error("reglages", $"Lecture de {path} impossible, réglages par défaut", ex);
        }
        return new ReceiverSettings();
    }

    public static void Save(ReceiverSettings settings, string? path = null)
    {
        path ??= DefaultPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(settings, Options));
        File.Move(tmp, path, overwrite: true);
    }
}
