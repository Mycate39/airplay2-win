using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using AirPlay2Win.Core.Logging;

namespace AirPlay2Win.App;

public partial class LogWindow : Window
{
    private const int MaxLines = LogBuffer.Capacity;
    private readonly ObservableCollection<string> _lines = new();

    public LogWindow()
    {
        InitializeComponent();
        Lines.ItemsSource = _lines;
        Reload();
        App.Logs.LineAdded += OnLine;
        Closed += (_, _) => App.Logs.LineAdded -= OnLine;
    }

    private bool ShowDebug => DebugBox.IsChecked == true;

    private bool Visible(LogLevel level) => ShowDebug || level >= LogLevel.Info;

    private void Reload()
    {
        _lines.Clear();
        foreach (var (level, line) in App.Logs.Snapshot())
            if (Visible(level)) _lines.Add(line);
        ScrollToEnd();
    }

    private void OnLine(LogLevel level, string line)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!Visible(level)) return;
            _lines.Add(line);
            while (_lines.Count > MaxLines) _lines.RemoveAt(0);
            if (FollowBox.IsChecked == true) ScrollToEnd();
        });
    }

    private void ScrollToEnd()
    {
        if (_lines.Count > 0) Lines.ScrollIntoView(_lines[^1]);
    }

    private void Filter_Changed(object sender, RoutedEventArgs e)
    {
        if (IsLoaded) Reload();
    }

    private void Clear_Click(object sender, RoutedEventArgs e) => _lines.Clear();

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        var selected = Lines.SelectedItems.Cast<string>().ToList();
        Clipboard.SetText(string.Join(Environment.NewLine, selected.Count > 0 ? selected : _lines));
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Log.Directory}\"") { UseShellExecute = true });
}
