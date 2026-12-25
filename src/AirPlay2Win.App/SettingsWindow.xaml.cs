using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using AirPlay2Win.Core.Config;
using AirPlay2Win.Core.Logging;
using NAudio.CoreAudioApi;

namespace AirPlay2Win.App;

public partial class SettingsWindow : Window
{
    private sealed record Choice(string Name, string? Id);

    private readonly ReceiverHost _host;
    private readonly ReceiverSettings _settings;
    private readonly Action _showLog;
    private readonly DispatcherTimer _timer;
    private bool _loading = true;

    public SettingsWindow(ReceiverHost host, ReceiverSettings settings, Action showLog)
    {
        InitializeComponent();
        _host = host;
        _settings = settings;
        _showLog = showLog;

        NameBox.Text = settings.Name;
        LoadDevices();
        LoadInterfaces();
        GainSlider.Value = settings.LocalGainPercent;
        IgnoreIphoneVolume.IsChecked = settings.VolumeRangeDb <= 0;
        AutoLatencyBox.IsChecked = settings.AutoLatency;
        ShowLatency();
        StartupBox.IsChecked = StartupRegistration.IsEnabled;
        UpdateGainLabel();
        _loading = false;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => RefreshStatus();
        _timer.Start();
        Closed += (_, _) => _timer.Stop();
        RefreshStatus();
    }

    private void LoadDevices()
    {
        var items = new List<Choice> { new("Périphérique par défaut de Windows", null) };
        try
        {
            using var e = new MMDeviceEnumerator();
            foreach (var d in e.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
                items.Add(new Choice(d.FriendlyName, d.ID));
        }
        catch (Exception ex) { Log.Error("app", "Liste des sorties audio", ex); }
        DeviceBox.ItemsSource = items;
        DeviceBox.SelectedItem = items.FirstOrDefault(i => i.Id == _settings.OutputDeviceId) ?? items[0];
    }

    private void LoadInterfaces()
    {
        var items = new List<Choice> { new("Automatique (recommandé)", null) };
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            var v4 = ni.GetIPProperties().UnicastAddresses.FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork)?.Address;
            if (v4 is null) continue;
            items.Add(new Choice($"{ni.Name} — {v4} ({ni.Description})", ni.Name));
        }
        InterfaceBox.ItemsSource = items;
        InterfaceBox.SelectedItem = items.FirstOrDefault(i => i.Id == _settings.Interface) ?? items[0];
    }

    private void RefreshStatus()
    {
        StatusText.Text = TrayIcon.StatusText(_host, out _);
        var snap = _host.Snapshot();
        StatusDetail.Text = snap?.Sessions.FirstOrDefault(s => s.Stream is not null) is { } s
            ? $"{s.Stream} — tampon {s.BufferedSeconds:F1} s{(s.AutoLatency is { } a ? $"\nCalage automatique : {a}" : "")}"
            : snap is null ? "" : $"Visible sous le nom « {snap.Name} » sur le réseau.";
    }

    // ───────── réglages appliqués à chaud ─────────

    private void GainSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        UpdateGainLabel();
        LiveSetting_Changed(sender, e);
    }

    private void UpdateGainLabel() => GainLabel.Text = GainSlider.Value > 100 ? $"{GainSlider.Value:0} % ▲" : $"{GainSlider.Value:0} %";

    private void LatencySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_loading) LatencyBox.Text = LatencySlider.Value.ToString("0", CultureInfo.InvariantCulture);
        LiveSetting_Changed(sender, e);
    }

    /// <summary>Le curseur montre le décalage du mode choisi : chaque mode garde le sien.</summary>
    private void AutoLatency_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _settings.AutoLatency = AutoLatencyBox.IsChecked == true;
        _loading = true;
        ShowLatency();
        _loading = false;
        LiveSetting_Changed(sender, e);
    }

    private void ShowLatency()
    {
        LatencyLabel.Text = _settings.AutoLatency ? "Réglage fin, en plus du calage automatique (ms)" : "Décalage de latence (ms)";
        LatencySlider.Value = _settings.ManualLatencyMs;
        LatencyBox.Text = LatencySlider.Value.ToString("0", CultureInfo.InvariantCulture);
    }

    private void LatencyBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) CommitLatencyBox();
    }

    private void LatencyBox_LostFocus(object sender, RoutedEventArgs e) => CommitLatencyBox();

    private void CommitLatencyBox()
    {
        if (double.TryParse(LatencyBox.Text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
            LatencySlider.Value = Math.Clamp(v, LatencySlider.Minimum, LatencySlider.Maximum);
        LatencyBox.Text = LatencySlider.Value.ToString("0", CultureInfo.InvariantCulture);
    }

    private void LiveSetting_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _settings.LocalGainPercent = GainSlider.Value;
        _settings.VolumeRangeDb = IgnoreIphoneVolume.IsChecked == true ? 0 : AirPlay2Win.Core.Audio.AudioPlayer.DefaultVolumeRangeDb;
        _settings.ManualLatencyMs = LatencySlider.Value;
        _host.ApplyLive();
        TrySave();
    }

    // ───────── boutons ─────────

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        var name = NameBox.Text.Trim();
        if (name.Length == 0)
        {
            MessageBox.Show(this, "Le nom de l'enceinte ne peut pas être vide.", "AirPlay2Win", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        CommitLatencyBox();

        var device = (DeviceBox.SelectedItem as Choice)?.Id;
        var iface = (InterfaceBox.SelectedItem as Choice)?.Id;
        var needsRestart = name != _settings.Name || device != _settings.OutputDeviceId || iface != _settings.Interface;
        _settings.Name = name;
        _settings.OutputDeviceId = device;
        _settings.Interface = iface;

        try
        {
            if (StartupBox.IsChecked != StartupRegistration.IsEnabled) StartupRegistration.Set(StartupBox.IsChecked == true);
        }
        catch (Exception ex)
        {
            Log.Error("app", "Impossible de modifier le démarrage automatique", ex);
        }

        TrySave();
        if (needsRestart)
        {
            SaveButton.IsEnabled = false;
            StatusText.Text = "Redémarrage du récepteur…";
            await _host.RestartAsync();
            SaveButton.IsEnabled = true;
        }
        RefreshStatus();
    }

    private void TrySave()
    {
        try { App.SaveSettings(); }
        catch (Exception ex) { Log.Error("app", "Enregistrement des réglages impossible", ex); }
    }

    private void Firewall_Click(object sender, RoutedEventArgs e)
    {
        var script = Path.Combine(AppContext.BaseDirectory, "firewall.ps1");
        if (!File.Exists(script))
        {
            MessageBox.Show(this, $"Script introuvable : {script}", "AirPlay2Win", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        var answer = MessageBox.Show(this,
            "AirPlay2Win va ouvrir dans le pare-feu Windows :\n" +
            "  • TCP 7000 (commandes AirPlay)\n  • UDP 319 et 320 (horloge PTP)\n  • TCP et UDP 7001 à 7010 (audio)\n\n" +
            "uniquement pour le réseau local, y compris en profil « Public ».\nWindows va demander les droits administrateur. Continuer ?",
            "Pare-feu", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;
        try
        {
            Process.Start(new ProcessStartInfo("powershell.exe",
                $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\" -IncludePublic")
            {
                UseShellExecute = true,
                Verb = "runas",
            });
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // l'utilisateur a refusé l'élévation
        }
    }

    private void Log_Click(object sender, RoutedEventArgs e) => _showLog();

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
