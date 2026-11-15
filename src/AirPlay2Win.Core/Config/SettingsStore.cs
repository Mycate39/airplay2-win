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
            if (File.Exists(path) && JsonSerializer.Deserialize<ReceiverSettings>(File.ReadAllText(path), Options) is { } s)
            {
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
