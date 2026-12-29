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
        _enabled = state is "Running" or "Waiting";
        MonitorToggle.Visibility = configure is not null && (state is "Running" or "Waiting" or "Off")
            ? Visibility.Visible : Visibility.Collapsed;
        MonitorToggle.Content = UiText.Get(_enabled ? "Oprește monitorizarea" : "Activează monitorizarea");
        MonitorMessage.Text = UiText.Get(state switch
        {
            "Running" => "Activă pentru cozile locale, inclusiv când PrintControl este închis.",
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
        var question = _enabled
            ? UiText.Format($"Oprești monitorizarea tuturor cozilor locale de pe {MachineLabel.Text}? Istoricul existent se păstrează.")
            : UiText.Format($"Activezi pe {MachineLabel.Text} monitorizarea tuturor cozilor locale? Kitul va porni monitorul acum și la pornirea Windows. Se salvează doar numele imprimantei, starea și ora.");
        if (MessageBox.Show(this, question, Title, MessageBoxButton.YesNo, MessageBoxImage.Question,
                MessageBoxResult.No) != MessageBoxResult.Yes) return;
        _changing = true;
        CloseHistory.IsEnabled = MonitorToggle.IsEnabled = false;
        MonitorMessage.Text = UiText.Get("Se configurează monitorizarea…");
        try { ConfigureMonitor(await _configure(!_enabled), _configure); }
        catch (Exception) { ConfigureMonitor("Failed", null); }
        finally
        {
            _changing = false;
            CloseHistory.IsEnabled = MonitorToggle.IsEnabled = true;
        }
    }

    private async void HistoryLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= HistoryLoaded;
        try
        {
            var (entries, writeFailed) = await _read();
            SaveWarning.Visibility = writeFailed ? Visibility.Visible : Visibility.Collapsed;
            if (entries.Length == 0)
            {
                EmptyMessage.Text = UiText.Get("Încă nu există stări înregistrate pentru această imprimantă.");
                return;
            }
            HistoryGrid.ItemsSource = entries.Select(entry => new HistoryRow(
                entry.ObservedAt.LocalDateTime.ToString("G", CultureInfo.CurrentCulture),
                UiText.Get(entry.Status), Printer.ColorForStatus(entry.Status))).ToArray();
            EmptyMessage.Visibility = Visibility.Collapsed;
            HistoryGrid.Visibility = Visibility.Visible;
        }
        catch (Exception error) when (PrinterHistory.IsStorageError(error))
        {
            EmptyMessage.Text = UiText.Get("Istoricul imprimantei nu a putut fi citit de pe acest PC.");
            EmptyMessage.Foreground = (System.Windows.Media.Brush)FindResource("StatusError");
        }
    }

    private sealed record HistoryRow(string LocalTime, string Status, string Color);
}
