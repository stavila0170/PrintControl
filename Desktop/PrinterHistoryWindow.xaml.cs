using System.Globalization;
using System.Windows;

namespace PrintControl;

internal partial class PrinterHistoryWindow : Window
{
    private readonly Func<Task<(PrinterHistoryEntry[] Entries, bool WriteFailed)>> _read;
    private Func<bool, Task<string>>? _configure;
    private bool _enabled, _changing;

    internal PrinterHistoryWindow(string printer, string machine, Func<Task<(PrinterHistoryEntry[], bool)>> read)
    {
        _read = read;
        InitializeComponent();
        PrinterTitle.Text = printer;
        MachineLabel.Text = machine;
        Closing += (_, e) => { if (_changing) e.Cancel = true; };
    }

    internal void ConfigureMonitor(string state, Func<bool, Task<string>>? configure)
    {
        _configure = configure;
        Height = 575;
        MinHeight = 470;
        MonitorPanel.Visibility = Visibility.Visible;
        var upgradeAvailable = state is "Legacy" or "RunningV2" or "WaitingV2" or "RunningV3" or "WaitingV3";
        _enabled = upgradeAvailable || state is "Running" or "Waiting" or "RunningNoLog";
        UpgradeMonitor.Visibility = upgradeAvailable && configure is not null ? Visibility.Visible : Visibility.Collapsed;
        MonitorToggle.Visibility = configure is not null && (_enabled || state == "Off")
            ? Visibility.Visible : Visibility.Collapsed;
        MonitorToggle.Content = UiText.Get(_enabled ? "Oprește monitorizarea" : "Activează monitorizarea");
        MonitorMessage.Text = UiText.Get(state switch
        {
            "Running" => "Monitorizare activă prin Spooler și PrintService (307), inclusiv titlurile raportate de Windows.",
            "RunningNoLog" => "Doar Spooler este activ. Verifică accesul monitorului la jurnalul PrintService și repornește monitorizarea.",
            _ when upgradeAvailable => "Actualizează monitorul pentru a înregistra și lucrările din jurnalul Windows PrintService (307).",
            "Waiting" => "Monitorul este instalat, dar nu a confirmat conectarea la Spooler. Reîmprospătează inventarul.",
            "Off" => "Oprită. Se păstrează istoricul colectat.",
            "Reconnect" => "Reconectează stația cu acces administrativ pentru a verifica monitorizarea.",
            "Unsupported" or "Error-kit" => "Monitorizarea necesită kitul din folderul standard.",
            "Error-conflict" => "Există deja o altă sarcină sau un alt modul cu același nume. Verifică stația.",
            "Unavailable" => "Nu s-a putut citi starea monitorului. Verifică inventarul stației.",
            _ => "Stația nu a confirmat modificarea. Verifică accesul Mesh și reîmprospătează inventarul."
        });
    }

    private async void MonitorClick(object sender, RoutedEventArgs e)
    {
        if (_changing || _configure is null) return;
        var enable = !_enabled || sender == UpgradeMonitor;
        var question = !enable
            ? UiText.Format($"Oprești monitorizarea tuturor cozilor locale de pe {MachineLabel.Text}? Istoricul existent se păstrează.")
            : UiText.Format($"Activezi monitorizarea tuturor cozilor locale pe {MachineLabel.Text}? Monitorul pornește acum și la pornirea Windows. Jurnalul PrintService/Operational rămâne activ și după oprirea monitorului. Istoricul salvat pe stație și importat prin Mesh poate include titluri cu date sensibile.");
        if (MessageBox.Show(this, question, Title, MessageBoxButton.YesNo, MessageBoxImage.Question,
                MessageBoxResult.No) != MessageBoxResult.Yes) return;
        _changing = true;
        CloseHistory.IsEnabled = MonitorToggle.IsEnabled = UpgradeMonitor.IsEnabled = false;
        MonitorMessage.Text = UiText.Get("Se configurează monitorizarea…");
        try { ConfigureMonitor(await _configure(enable), _configure); }
        catch (Exception) { ConfigureMonitor("Failed", null); }
        finally
        {
            _changing = false;
            CloseHistory.IsEnabled = MonitorToggle.IsEnabled = UpgradeMonitor.IsEnabled = true;
        }
    }

    private void HistoryLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= HistoryLoaded;
        RefreshEntries();
    }

    private int _revision;
    private PrinterHistoryEntry[]? _shown;
    internal async void RefreshEntries()
    {
        var revision = ++_revision;
        try
        {
            var (entries, writeFailed) = await _read();
            if (_revision != revision || !IsLoaded) return;
            SaveWarning.Visibility = writeFailed ? Visibility.Visible : Visibility.Collapsed;
            if (_shown?.SequenceEqual(entries) == true) return;
            _shown = entries;
            if (entries.Length == 0)
            {
                HistoryGrid.Visibility = Visibility.Collapsed;
                EmptyMessage.Visibility = Visibility.Visible;
                EmptyMessage.Text = UiText.Get("Încă nu există stări înregistrate pentru această imprimantă.");
                return;
            }
            HistoryGrid.ItemsSource = entries.Select(entry => new HistoryRow(
                (entry.Partial ? "≤ " : "") + entry.ObservedAt.LocalDateTime.ToString("dd.MM.yyyy HH:mm:ss", CultureInfo.CurrentCulture),
                UiText.Get(entry.Status), TestPage.IsCommand(entry.Status) ? TestPage.Color(entry.Status) : Printer.ColorForStatus(entry.Status), entry.Duration,
                entry.Pages is > 0 ? entry.Pages.Value.ToString(CultureInfo.CurrentCulture) : "—",
                TestPage.IsCommand(entry.Status) ? UiText.Get("Pagină de test · PrintControl") : entry.Document)).ToArray();
            EmptyMessage.Visibility = Visibility.Collapsed;
            HistoryGrid.Visibility = Visibility.Visible;
        }
        catch (Exception error) when (PrinterHistory.IsStorageError(error))
        {
            EmptyMessage.Text = UiText.Get("Istoricul imprimantei nu a putut fi citit de pe acest PC.");
            EmptyMessage.Foreground = (System.Windows.Media.Brush)FindResource("StatusError");
        }
    }

    private sealed record HistoryRow(string LocalTime, string Status, string Color, string Duration, string Pages, string? Document);
}
