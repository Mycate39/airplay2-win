using System.Windows;
using AirPlay2Win.Core.Config;
using AirPlay2Win.Core.Logging;

namespace AirPlay2Win.App;

/// <summary>
/// Application de la zone de notification : pas de fenêtre principale, une icône près de l'horloge.
/// Une seule instance à la fois (deux récepteurs se disputeraient les ports 7000/319/320).
/// </summary>
public partial class App : Application
{
    private Mutex? _singleInstance;
    private TrayIcon? _tray;

    public static ReceiverHost Host { get; private set; } = null!;
    public static LogBuffer Logs { get; } = new();
    public static ReceiverSettings Settings { get; private set; } = null!;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstance = new Mutex(true, @"Local\AirPlay2Win.SingleInstance", out var first);
        if (!first)
        {
            MessageBox.Show("AirPlay2Win est déjà lancé : regarde près de l'horloge (zone de notification).",
                "AirPlay2Win", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        Log.Console = false;
        Logs.Attach();
        DispatcherUnhandledException += (_, ex) =>
        {
            Log.Error("app", "Erreur inattendue", ex.Exception);
            ex.Handled = true;
        };

        try { StartupRegistration.RepairIfMoved(); }
        catch (Exception ex) { Log.Error("app", "Vérification du démarrage automatique", ex); }

        Settings = SettingsStore.Load();
        Host = new ReceiverHost(Settings);
        _tray = new TrayIcon(Host, Settings);
        Log.Info("app", $"AirPlay2Win {typeof(App).Assembly.GetName().Version} démarré — journaux dans {Log.Directory}");

        await Host.StartAsync();
        if (e.Args.Contains("--settings")) _tray.ShowSettings();
    }

    public static void SaveSettings() => SettingsStore.Save(Settings);

    public async Task QuitAsync()
    {
        _tray?.Dispose();
        await Host.StopAsync();
        Log.Flush();
        _singleInstance?.ReleaseMutex();
        Shutdown();
    }
}
