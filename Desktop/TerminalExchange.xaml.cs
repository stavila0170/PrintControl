using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace PrintControl;

public partial class TerminalExchange : Window
{
    private readonly TerminalCommand _command;
    private readonly DispatcherTimer? _clipboardTimer;
    private string? _lastBlock;

    public TerminalExchange(TerminalCommand command, bool quickClipboard = false)
    {
        _command = command;
        InitializeComponent();
        Destination.Text = command.Machine is null ? UiText.Get("Conectare prin terminal") : UiText.Format($"Comandă pentru {command.Machine}");
        CommandText.Text = TerminalBridge.CommandPrefix + TerminalBridge.EncodeCommand(command);
        if (quickClipboard)
        {
            _clipboardTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            _clipboardTimer.Tick += CheckClipboard;
            Loaded += (_, _) =>
            {
                CopyCommand();
                _clipboardTimer.Start();
            };
            Closed += (_, _) =>
            {
                _clipboardTimer.Stop();
                _clipboardTimer.Tick -= CheckClipboard;
            };
        }
    }

    public TerminalReply? Result { get; private set; }

    private void CopyCommand(object sender, RoutedEventArgs args) => CopyCommand();

    private void CopyCommand()
    {
        try
        {
            Clipboard.SetText(CommandText.Text);
            Message.Text = _clipboardTimer is null ? UiText.Get("Comanda a fost copiată.")
                : UiText.Get("Comanda a fost copiată. Lipește-o în terminal, apoi copiază blocul de răspuns.");
            ResponseText.Focus();
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            CommandText.Focus();
            CommandText.SelectAll();
            Message.Text = UiText.Get("Copiază cu Ctrl+C textul selectat.");
        }
    }

    private void CheckClipboard(object? sender, EventArgs args)
    {
        try { ImportText(Clipboard.GetText(), automatic: true); }
        catch (System.Runtime.InteropServices.ExternalException) { }
    }

    private void ImportReply(object sender, RoutedEventArgs args) => ImportText(ResponseText.Text, automatic: false);

    private void ImportText(string text, bool automatic)
    {
        if (automatic)
        {
            if (text == _lastBlock || !text.Contains("PRINTCONTROL-BEGIN", StringComparison.Ordinal) ||
                !text.Contains("PRINTCONTROL-END", StringComparison.Ordinal)) return;
            _lastBlock = text;
        }
        try
        {
            Result = TerminalBridge.ReadReply(text, _command);
            DialogResult = true;
        }
        catch (Exception exception) when (exception is InvalidDataException or FormatException or System.Text.Json.JsonException or IOException)
        {
            if (automatic) return;
            Message.Text = UiText.Get(exception.Message);
            ResponseText.Focus();
        }
    }
}
