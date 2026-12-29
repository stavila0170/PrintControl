using System.Globalization;
using System.Windows;

namespace PrintControl;

internal partial class PrinterHistoryWindow : Window
{
    private readonly Func<Task<(PrinterHistoryEntry[] Entries, bool WriteFailed)>> _read;

    internal PrinterHistoryWindow(string printer, string machine, Func<Task<(PrinterHistoryEntry[], bool)>> read)
    {
        _read = read;
        InitializeComponent();
        PrinterTitle.Text = printer;
        MachineLabel.Text = machine;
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
