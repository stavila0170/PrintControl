using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Interop;
using System.Windows.Threading;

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
    private sealed record Snapshot(string Machine, bool Admin, int Missing, Device[] Rows, bool CycleConfirmed,
        string? Stamp, bool Unchanged);
    private sealed record Device(string Id, string Name, string Port, string Kind, string Service,
        string State, int Code, bool Allowed, string? Parent, string? Controller, string? Maker, string? Description, int Cycle)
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
    private readonly DispatcherTimer _watch = new();
    private HwndSource? _source;
    private bool _stale, _confirming, _pendingChange;
    private Task _poll = Task.CompletedTask;
    private DateTime _fullRead;
    private readonly CancellationTokenSource _closed = new();

    internal UsbWindow(ITarget target, string label)
    {
        _target = target;
        InitializeComponent();
        Heading.Text = Title + " · " + label;
        foreach (Control view in new Control[] { Branches, Devices })
        {
            var menu = new ContextMenu();
            foreach (var button in new[] { Enable, Disable, Restart, CyclePort })
            {
                var item = new MenuItem { Header = button.Content };
                item.SetBinding(IsEnabledProperty, new System.Windows.Data.Binding("IsEnabled") { Source = button });
                item.SetBinding(ForegroundProperty, new System.Windows.Data.Binding("IsEnabled") {
                    Source = button, Converter = new MenuColor() });
                item.Click += (_, e) => Run(button, e);
                menu.Items.Add(item);
            }
            var copy = new MenuItem { Header = UiText.Get("Copiază detaliile") };
            copy.Click += (_, _) =>
            {
                try { Clipboard.SetText(Report.Text); }
                catch (System.Runtime.InteropServices.COMException) { System.Media.SystemSounds.Beep.Play(); }
            };
            menu.Items.Add(copy);
            view.ContextMenu = menu;
            view.PreviewMouseRightButtonDown += (_, e) =>
            {
                for (var element = e.OriginalSource as Visual; element != null; element = VisualTreeHelper.GetParent(element) as Visual)
                {
                    if (element is TreeViewItem node) { node.IsSelected = true; return; }
                    if (element is DataGridRow row) { row.IsSelected = true; return; }
                }
                if (e.OriginalSource is not TextBox) e.Handled = true;
            };
        }
        _watch.Tick += async (_, _) =>
        {
            _watch.Stop();
            if (!_reading && _poll.IsCompleted && CanPoll()) await (_poll = Poll());
            Schedule();
        };
        Loaded += async (_, _) =>
        {
            if (_target is WindowsTarget { IsLocal: true })
            {
                _source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
                _source?.AddHook(DeviceChange);
            }
            await Read("usbList");
        };
        Closing += (_, e) => e.Cancel = _changing;
        Closed += (_, _) =>
        {
            _watch.Stop();
            _source?.RemoveHook(DeviceChange);
            _closed.Cancel();
        };
    }

    private bool CanPoll() => IsVisible && WindowState != WindowState.Minimized && !_confirming &&
        !Branches.ContextMenu.IsOpen && !Devices.ContextMenu.IsOpen && !_closed.IsCancellationRequested;

    private IntPtr DeviceChange(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == 0x219 && wParam.ToInt32() is 7 or 0x8000 or 0x8004)
        {
            _pendingChange = true;
            Schedule();
        }
        return IntPtr.Zero;
    }

    private void Schedule()
    {
        _watch.Stop();
        if (_closed.IsCancellationRequested || _reading || !_poll.IsCompleted) return;
        _watch.Interval = TimeSpan.FromSeconds(!CanPoll() ? 2 : _pendingChange ? 0.8 :
            _stale ? 20 : _source != null ? 15 : 5);
        _watch.Start();
    }

    private void CheckedNow()
    {
        _stale = false;
        Live.Foreground = Brushes.SeaGreen;
        Live.Text = UiText.Get("Verificat la") + " " + DateTime.Now.ToString("HH:mm:ss");
    }

    private void Failed(string error)
    {
        _stale = true;
        Live.Foreground = Info.Foreground = Brushes.Firebrick;
        Live.Text = UiText.Get("Actualizare eșuată. Se reîncearcă automat.");
        Info.Text = error;
        Buttons();
    }

    private async Task Poll()
    {
        var stamp = _pendingChange || _stale || DateTime.UtcNow - _fullRead > TimeSpan.FromMinutes(2)
            ? null : _data?.Stamp;
        _pendingChange = false;
        try
        {
            var next = (await _target.SendAsync(new PrintRequest("usbList", PlanToken: stamp), _closed.Token)).Read<Snapshot>();
            if (_reading || !CanPoll()) { _pendingChange = true; return; }
            if (next.Unchanged && stamp != null && next.Stamp == stamp && next.Machine == _data?.Machine)
            {
                CheckedNow();
                return;
            }
            if (next.Rows == null) throw new InvalidOperationException("Invalid USB inventory");
            var redraw = _stale || _data == null || next.Machine != _data.Machine || next.Admin != _data.Admin ||
                next.Missing != _data.Missing || !next.Rows.SequenceEqual(_data.Rows);
            _data = next;
            _fullRead = DateTime.UtcNow;
            Heading.Text = Title + " · " + next.Machine;
            CheckedNow();
            if (redraw) Apply();
        }
        catch (Exception ex)
        {
            if (!_reading && !_closed.IsCancellationRequested) Failed(UiText.Get(ex.Message));
        }
    }

    private sealed class MenuColor : System.Windows.Data.IValueConverter
    {
        public object Convert(object value, Type type, object parameter, System.Globalization.CultureInfo culture) =>
            value is true ? Brushes.DarkBlue : Brushes.DimGray;
        public object ConvertBack(object value, Type type, object parameter, System.Globalization.CultureInfo culture) =>
            throw new NotSupportedException();
    }
    private void Filter(object sender, RoutedEventArgs e) => Apply();
    private void Apply(string? selected = null)
    {
        if (Devices == null) return;
        selected ??= _selected?.Id;
        var term = Search.Text.Trim();
        Hint.Visibility = term.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var rows = (_data?.Rows ?? []).Where(d =>
            (Remembered.IsChecked == true || d.State != "Disconnected") &&
            (Free.IsChecked == true || d.State != "Free") &&
            $"{d.Name} {d.Id} {d.Port} {d.Kind} {d.Service} {d.Label} {d.VidPid} {d.Controller} {d.Description} {d.Maker}".Contains(term, StringComparison.OrdinalIgnoreCase))
            .OrderBy(d => d.State is "Disconnected" ? 2 : d.State is "Free" ? 1 : 0)
            .ThenBy(d => d.Port).ThenBy(d => d.Name).ToArray();
        if (term.Length > 0 && rows.Length == 1) selected = rows[0].Id;
        if (!rows.Any(d => d.Id == selected)) selected = null;
        Devices.ItemsSource = rows;
        _selected = null;
        var tree = TreeMode.IsChecked == true;
        Topology.Visibility = tree ? Visibility.Visible : Visibility.Collapsed;
        Devices.Visibility = tree ? Visibility.Collapsed : Visibility.Visible;
        Branches.Items.Clear();
        if (tree && _data != null) BuildTree(rows, selected);
        if (!string.IsNullOrEmpty(selected))
        {
            var match = rows.FirstOrDefault(d => d.Id == selected);
            Devices.SelectedItem = match;
            // WPF can retain an equal record without raising SelectionChanged.
            if (!tree) _selected = match;
        }
        if (_data != null)
        {
            var count = _data.Rows.Count(d => d.State == "Free");
            Counts.Text = UiText.Format($"Afișate {rows.Length} din {_data.Rows.Length} · Porturi libere {count} · Huburi necitite {_data.Missing}");
        }
        Buttons();
    }

    private Device? _selected;
    private void BuildTree(Device[] rows, string? selected)
    {
        var root = new TreeViewItem { Header = _data!.Machine, IsExpanded = true };
        Branches.Items.Add(root);
        var nodes = new Dictionary<string, TreeViewItem>(StringComparer.OrdinalIgnoreCase);
        var building = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var records = _data.Rows.Where(d => d.Id.Length > 0).DistinctBy(d => d.Id)
            .ToDictionary(d => d.Id, StringComparer.OrdinalIgnoreCase);
        TreeViewItem Add(Device d)
        {
            var key = d.Id.Length > 0 ? d.Id : "#" + d.Port;
            if (nodes.TryGetValue(key, out var existing)) return existing;
            building.Add(key);
            var node = nodes[key] = new TreeViewItem { IsExpanded = true, Tag = d,
                Header = new TextBlock { Text = (d.Port.StartsWith("Hub ") ? $"[{d.Port}]  " : "") +
                    d.Name + "   ·   " + d.Label, Margin = new Thickness(3,4,3,4),
                    Foreground = (Brush)new BrushConverter().ConvertFromString(d.Color)! } };
            var label = (TextBlock)node.Header;
            var normal = label.Foreground;
            node.Selected += (_, e) => { if (e.OriginalSource == node) { label.Foreground = Brushes.White; label.Background = new SolidColorBrush(Color.FromRgb(20,78,128)); } };
            node.Unselected += (_, e) => { if (e.OriginalSource == node) { label.Foreground = normal; label.Background = null; } };
            var parent = root;
            if (d.State == "Disconnected")
            {
                if (!nodes.TryGetValue("#offline", out parent))
                {
                    parent = nodes["#offline"] = new TreeViewItem { Header = UiText.Get("Deconectat"), IsExpanded = true };
                    root.Items.Add(parent);
                }
            }
            else if (d.Parent is { Length: > 0 } id)
            {
                if (records.TryGetValue(id, out var owner) && !building.Contains(id) && building.Count < 32) parent = Add(owner);
                else if (!string.IsNullOrEmpty(d.Controller))
                {
                    if (!nodes.TryGetValue(id, out parent))
                    {
                        parent = nodes[id] = new TreeViewItem { Header = d.Controller, IsExpanded = true };
                        root.Items.Add(parent);
                    }
                }
            }
            building.Remove(key);
            parent.Items.Add(node);
            return node;
        }
        foreach (var d in rows.OrderBy(d => int.TryParse(d.Port.Split('/').Last(), out var number) ? number : 0)) Add(d);
        if (!string.IsNullOrEmpty(selected) && nodes.TryGetValue(selected, out var found))
        {
            found.IsSelected = true;
            _selected = found.Tag as Device;
        }
    }

    private void NodeChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (TreeMode.IsChecked != true) return;
        _selected = (e.NewValue as TreeViewItem)?.Tag as Device;
        Buttons();
    }
    private void SelectDevice(object sender, SelectionChangedEventArgs e)
    {
        if (TreeMode.IsChecked == true) return;
        _selected = Devices.SelectedItem as Device;
        Buttons();
    }
    private void Buttons()
    {
        var d = _selected;
        Report.Text = d == null ? UiText.Get("Selectează un dispozitiv pentru detalii.") :
            string.Join("\n\n", new (string Label, string? Value)[] {
                ("Dispozitiv", d.Name), ("Stare", d.Label), ("Port", d.Port), ("Controler", d.Controller),
                ("Producător", d.Maker), ("Clasă", d.Kind), ("Serviciu", d.Service), ("VID / PID", d.VidPid),
                ("ID", d.Id), ("ID părinte", d.Parent) }.Where(x => !string.IsNullOrWhiteSpace(x.Value))
                .Select(x => UiText.Get(x.Label) + "\n" + x.Value));
        var allowed = !_reading && !_stale && _data?.Admin == true && d?.Allowed == true;
        Enable.IsEnabled = allowed && d?.State == "Disabled";
        Disable.IsEnabled = Restart.IsEnabled = allowed && d?.State is "Connected" or "Error";
        CyclePort.IsEnabled = Restart.IsEnabled && d is { Cycle: > 0 and <= 255, Parent.Length: > 0 };
        Refresh.IsEnabled = !_reading;
        TreeMode.IsEnabled = Branches.IsEnabled = Search.IsEnabled = Remembered.IsEnabled = Free.IsEnabled = Devices.IsEnabled = !_changing;
        Details.Text = d == null ? "" : $"{d.Name}   ·   {d.Port}   {d.Id}";
        if (_reading || _data == null || _stale) return;
        Info.Foreground = Brushes.DarkSlateGray;
        Info.Text = UiText.Get(!_data.Admin ? "Pentru comenzi USB sunt necesare drepturi de administrator." :
            d == null ? "Selectează un dispozitiv pentru detalii." :
            d.State == "Free" ? "Port liber. Comenzile se aplică dispozitivelor." :
            d.State == "Disconnected" ? "Reconectează fizic dispozitivul pentru a-l administra." :
            d.Service.StartsWith("usbhub", StringComparison.OrdinalIgnoreCase) ? "Selectează dispozitivul de sub hub. Hubul controlează mai multe porturi." :
            !allowed ? "Dispozitiv protejat sau nesuportat. Doar vizualizare." :
            !CyclePort.IsEnabled && Restart.IsEnabled ? "Portul direct nu a fost identificat sigur. Este disponibilă repornirea dispozitivului." :
            "Oprirea dezactivează dispozitivul în Windows. Pornirea îl reactivează.");
    }

    private async void Run(object sender, RoutedEventArgs e)
    {
        if (_reading || sender is not Button { Tag: string op } button) return;
        if (op == "usbList") { await Read(op); return; }
        if (_data == null || !button.IsEnabled || _selected is not Device d) return;
        var message = $"{button.Content} · {_data.Machine}\n\n{d.Name}\n{d.Port}\n{d.Id}\n\n" +
            (d.Kind.Equals("SmartCardReader", StringComparison.OrdinalIgnoreCase)
                ? UiText.Get("Întreruperea cititorului poate opri semnarea sau bloca sesiunea Windows.") + "\n" : "") +
            UiText.Get(op == "usbCycle" ? "Dispozitivul va fi deconectat și reconectat. Continui?" :
                "Operația poate întrerupe lucrările în curs. Continui?");
        _confirming = true;
        var answer = MessageBox.Show(this, message, Title, MessageBoxButton.YesNo, MessageBoxImage.Warning,
            MessageBoxResult.No);
        _confirming = false;
        if (answer == MessageBoxResult.Yes && !_stale) await Read(op, d);
    }

    private async Task Read(string op, Device? device = null)
    {
        _reading = true;
        _watch.Stop();
        _pendingChange = false;
        _changing = device != null;
        Buttons();
        Info.Foreground = Brushes.SteelBlue;
        Info.Text = UiText.Get(_changing ? "Se aplică operația USB…" : "Se citesc porturile și dispozitivele USB…");
        string? error = null;
        try
        {
            await _poll;
            _closed.Token.ThrowIfCancellationRequested();
            var request = device == null ? new PrintRequest(op) : op == "usbCycle" ?
                new PrintRequest(op, device.Id, Driver: device.Service, Port: device.Port, Address: _data!.Machine,
                    PlanToken: device.Parent, TcpPort: device.Cycle) :
                new PrintRequest(op, device.Id, Driver: device.Service, Port: device.Port, Address: _data!.Machine);
            _data = (await _target.SendAsync(request, _closed.Token)).Read<Snapshot>();
            Heading.Text = Title + " · " + _data.Machine;
            _fullRead = DateTime.UtcNow;
            CheckedNow();
        }
        catch (Exception ex)
        {
            error = UiText.Get(ex.Message switch
            {
                "Device changed or protected" => "Dispozitivul lipsește sau este protejat. Verifică selecția.",
                "USB port identity could not be verified" => "Portul USB nu a putut fi confirmat. Verifică selecția.",
                "USB driver changed" => "Driverul USB s-a schimbat. Verifică selecția.",
                _ => ex.Message
            });
            _stale = true;
            if (device != null && !_closed.IsCancellationRequested)
            {
                try
                {
                    _data = (await _target.SendAsync(new PrintRequest("usbList"), _closed.Token)).Read<Snapshot>();
                    CheckedNow();
                }
                catch (Exception retry) { error += " " + UiText.Get(retry.Message); }
            }
        }
        finally
        {
            _reading = _changing = false;
            if (!_closed.IsCancellationRequested)
            {
                Schedule();
                if (!_stale) Apply(device?.Id);
                if (_stale) Failed(error!);
                else if (error != null) { Info.Foreground = Brushes.Firebrick; Info.Text = error; }
                else if (op == "usbCycle")
                {
                    Info.Foreground = _data!.CycleConfirmed ? Brushes.SeaGreen : Brushes.Firebrick;
                    Info.Text = UiText.Get(_data.CycleConfirmed ? "Port repornit. Windows vede din nou dispozitivul." :
                        "Windows a acceptat repornirea portului, dar reconectarea nu este confirmată. Reîmprospătează lista.");
                }
                else if (device != null)
                {
                    Info.Foreground = Brushes.SeaGreen;
                    Info.Text = UiText.Get("Windows a confirmat starea dispozitivului.");
                }
            }
        }
    }
}
