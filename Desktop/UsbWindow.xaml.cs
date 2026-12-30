using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace PrintControl;

public partial class MainWindow
{
    private void OpenUsb(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (_target.Target is not { } target || !SupportsUsbDiscovery(target))
        {
            SetStatus(UiText.Get("Selectează acest PC sau conectează o stație prin Mesh ori WinRM."), true);
            return;
        }
        new UsbWindow(target, _target.Label) { Owner = this, Icon = Icon }.ShowDialog();
    }
}

internal partial class UsbWindow : Window
{
    private sealed record Snapshot(string Machine, bool Admin, int Missing, Device[] Rows);
    private sealed record Device(string Id, string Name, string Port, string Kind, string Service,
        string State, int Code, bool Allowed)
    {
        public string Label => UiText.Get(State switch
        {
            "Disabled" => "Dezactivat", "Disconnected" => "Deconectat", "Connected" => "Conectat",
            "Error" => "Eroare", "Free" => "Liber", _ => "Necunoscut"
        }) + (State == "Error" ? $" ({Code})" : "");
        public string Color => State switch
        {
            "Connected" => "#08745B", "Error" => "#C52C23", "Disabled" => "#995400", _ => "#56708B"
        };
        public string VidPid => Regex.Match(Id, @"VID_([0-9A-F]{4})&PID_([0-9A-F]{4})", RegexOptions.IgnoreCase)
            is { Success: true } m ? m.Result("$1 / $2") : "";
    }

    private readonly ITarget _target;
    private Snapshot? _data;
    private bool _reading, _changing;
    private readonly CancellationTokenSource _closed = new();

    internal UsbWindow(ITarget target, string label)
    {
        _target = target;
        InitializeComponent();
        Heading.Text = Title + " · " + label;
        Loaded += async (_, _) => await Read("usbList");
        Closing += (_, e) => e.Cancel = _changing;
        Closed += (_, _) => _closed.Cancel();
    }

    private void Filter(object sender, RoutedEventArgs e) => Apply();
    private void Apply(string? selected = null)
    {
        if (Devices == null) return;
        selected ??= (Devices.SelectedItem as Device)?.Id;
        var term = Search.Text.Trim();
        Hint.Visibility = term.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var rows = (_data?.Rows ?? []).Where(d =>
            (Remembered.IsChecked == true || d.State != "Disconnected") &&
            (Free.IsChecked == true || d.State != "Free") &&
            $"{d.Name} {d.Id} {d.Port} {d.Kind} {d.Service} {d.Label} {d.VidPid}".Contains(term, StringComparison.OrdinalIgnoreCase))
            .OrderBy(d => d.State is "Disconnected" ? 2 : d.State is "Free" ? 1 : 0)
            .ThenBy(d => d.Port).ThenBy(d => d.Name).ToArray();
        Devices.ItemsSource = rows;
        if (!string.IsNullOrEmpty(selected)) Devices.SelectedItem = rows.FirstOrDefault(d => d.Id == selected);
        if (_data != null)
        {
            var count = _data.Rows.Count(d => d.State == "Free");
            Counts.Text = UiText.Format($"Afișate {rows.Length} din {_data.Rows.Length} · Porturi libere {count} · Huburi necitite {_data.Missing}");
        }
        Buttons();
    }

    private void SelectDevice(object sender, SelectionChangedEventArgs e) => Buttons();
    private void Buttons()
    {
        var d = Devices.SelectedItem as Device;
        var allowed = !_reading && _data?.Admin == true && d?.Allowed == true;
        Enable.IsEnabled = allowed && d?.State == "Disabled";
        Disable.IsEnabled = Restart.IsEnabled = allowed && d?.State is "Connected" or "Error";
        Refresh.IsEnabled = !_reading;
        Search.IsEnabled = Remembered.IsEnabled = Free.IsEnabled = Devices.IsEnabled = !_changing;
        Details.Text = d == null ? "" : $"{d.Name}   ·   {d.Port}   {d.Id}";
        if (_reading || _data == null) return;
        Info.Foreground = Brushes.SteelBlue;
        Info.Text = UiText.Get(!_data.Admin ? "Pentru comenzi USB sunt necesare drepturi de administrator." :
            d == null ? "Selectează un dispozitiv pentru detalii." :
            d.State == "Free" ? "Port liber. Comenzile se aplică dispozitivelor." :
            d.State == "Disconnected" ? "Reconectează fizic dispozitivul pentru a-l administra." :
            !allowed ? "Dispozitiv protejat sau nesuportat. Doar vizualizare." :
            "Oprirea dezactivează dispozitivul în Windows. Pornirea îl reactivează.");
    }

    private async void Run(object sender, RoutedEventArgs e)
    {
        if (_reading || sender is not Button { Tag: string op } button) return;
        if (op == "usbList") { await Read(op); return; }
        if (_data == null || !button.IsEnabled || Devices.SelectedItem is not Device d) return;
        var message = $"{button.Content} · {_data.Machine}\n\n{d.Name}\n{d.Port}\n{d.Id}\n\n" +
            UiText.Get("Operația poate întrerupe lucrările în curs. Continui?");
        if (MessageBox.Show(this, message, Title, MessageBoxButton.YesNo, MessageBoxImage.Warning,
            MessageBoxResult.No) == MessageBoxResult.Yes) await Read(op, d);
    }

    private async Task Read(string op, Device? device = null)
    {
        _reading = true;
        _changing = device != null;
        Buttons();
        Info.Foreground = Brushes.SteelBlue;
        Info.Text = UiText.Get(_changing ? "Se aplică operația USB…" : "Se citesc porturile și dispozitivele USB…");
        string? error = null;
        try
        {
            var request = device == null ? new PrintRequest(op) :
                new PrintRequest(op, device.Id, Driver: device.Service, Port: device.Port, Address: _data!.Machine);
            _data = (await _target.SendAsync(request, _closed.Token)).Read<Snapshot>();
            Heading.Text = Title + " · " + _data.Machine;
        }
        catch (Exception ex)
        {
            _data = null;
            Counts.Text = "";
            error = UiText.Get(ex.Message);
        }
        finally
        {
            _reading = _changing = false;
            if (!_closed.IsCancellationRequested)
            {
                Apply(device?.Id);
                if (error != null) { Info.Foreground = Brushes.Firebrick; Info.Text = error; }
                else if (device != null)
                {
                    Info.Foreground = Brushes.SeaGreen;
                    Info.Text = UiText.Get("Windows a confirmat starea dispozitivului.");
                }
            }
        }
    }
}
