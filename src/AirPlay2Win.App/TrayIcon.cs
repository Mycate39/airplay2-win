using System.Windows;
using AirPlay2Win.Core.Config;
using AirPlay2Win.Core.Logging;
using Forms = System.Windows.Forms;

namespace AirPlay2Win.App;

/// <summary>Icône de la zone de notification et son menu.</summary>
public sealed class TrayIcon : IDisposable
{
    private readonly ReceiverHost _host;
    private readonly ReceiverSettings _settings;
    private readonly Forms.NotifyIcon _icon;
    private readonly Forms.ToolStripMenuItem _title;
    private readonly Forms.ToolStripMenuItem _status;
    private readonly Forms.ToolStripMenuItem _startup;
    private SettingsWindow? _settingsWindow;
    private LogWindow? _logWindow;
    private string? _lastError;

    public TrayIcon(ReceiverHost host, ReceiverSettings settings)
    {
        _host = host;
        _settings = settings;

        using var stream = typeof(TrayIcon).Assembly.GetManifestResourceStream("app.ico")!;
        var icon = new System.Drawing.Icon(stream, Forms.SystemInformation.SmallIconSize);

        _title = new Forms.ToolStripMenuItem { Enabled = false, Font = new System.Drawing.Font(Forms.Control.DefaultFont, System.Drawing.FontStyle.Bold) };
        _status = new Forms.ToolStripMenuItem { Enabled = false };
        _startup = new Forms.ToolStripMenuItem("Démarrer avec Windows") { CheckOnClick = true };
        _startup.Click += (_, _) => ToggleStartup();

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add(_title);
        menu.Items.Add(_status);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Paramètres…", null, (_, _) => ShowSettings());
        menu.Items.Add("Journal de debug…", null, (_, _) => ShowLog());
        menu.Items.Add(_startup);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Quitter", null, async (_, _) => await ((App)Application.Current).QuitAsync());
        menu.Opening += (_, _) => Refresh();

        _icon = new Forms.NotifyIcon { Icon = icon, ContextMenuStrip = menu, Visible = true };
        _icon.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) ShowSettings(); };

        _host.Changed += () => Application.Current.Dispatcher.BeginInvoke(Refresh);
        Refresh();
    }

    private void Refresh()
    {
        _title.Text = $"AirPlay2Win — « {_settings.Name} »";
        var text = StatusText(_host, out var shortText);
        _status.Text = text;
        _icon.Text = Truncate($"AirPlay2Win : {shortText}", 127);
        _startup.Checked = StartupRegistration.IsEnabled;

        if (_host.LastError is { } err && err != _lastError)
            _icon.ShowBalloonTip(5000, "AirPlay2Win", $"Le récepteur n'a pas démarré : {err}", Forms.ToolTipIcon.Error);
        _lastError = _host.LastError;
    }

    /// <summary>Texte d'état partagé avec la fenêtre de paramètres.</summary>
    public static string StatusText(ReceiverHost host, out string shortText)
    {
        if (host.LastError is { } err)
        {
            shortText = "arrêté (erreur)";
            return $"Arrêté : {err}";
        }
        var snap = host.Snapshot();
        if (snap is null)
        {
            shortText = "arrêté";
            return "Arrêté";
        }
        var playing = snap.Sessions.FirstOrDefault(s => s.Playing) ?? snap.Sessions.FirstOrDefault(s => s.Stream is not null);
        if (playing is not null)
        {
            var sync = playing.SyncErrorMs is { } ms ? $", synchro {ms:+0.00;-0.00} ms" : snap.PtpRunning ? ", ⚠ pas encore synchronisé" : ", sans synchro PTP";
            if (playing.CatchUpSeconds is { } left)
            {
                shortText = "attente de la suite du morceau";
                return $"⏳ « {playing.Client} » renvoie le début du morceau : le son arrive (encore {(int)left / 60} min {(int)left % 60:00} s de musique à passer)";
            }
            shortText = $"lecture depuis {playing.Client}";
            return $"▶ Lecture depuis « {playing.Client} »{sync}";
        }
        if (snap.Sessions.Count > 0)
        {
            shortText = $"connecté à {snap.Sessions[0].Client}";
            return $"Connecté à « {snap.Sessions[0].Client} »";
        }
        shortText = "en attente";
        return snap.PtpRunning ? "En attente d'un iPhone" : "En attente (horloge PTP indisponible)";
    }

    private void ToggleStartup()
    {
        try
        {
            StartupRegistration.Set(_startup.Checked);
            Log.Info("app", _startup.Checked ? "Démarrage avec Windows activé" : "Démarrage avec Windows désactivé");
        }
        catch (Exception ex)
        {
            Log.Error("app", "Impossible de modifier le démarrage automatique", ex);
            _startup.Checked = StartupRegistration.IsEnabled;
        }
    }

    public void ShowSettings()
    {
        if (_settingsWindow is null)
        {
            _settingsWindow = new SettingsWindow(_host, _settings, ShowLog);
            _settingsWindow.Closed += (_, _) => _settingsWindow = null;
            _settingsWindow.Show();
        }
        _settingsWindow.Activate();
    }

    public void ShowLog()
    {
        if (_logWindow is null)
        {
            _logWindow = new LogWindow();
            _logWindow.Closed += (_, _) => _logWindow = null;
            _logWindow.Show();
        }
        _logWindow.Activate();
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }
}
