using System.Windows;

namespace PrintControl;

internal sealed class TerminalTarget(Window owner, bool quickClipboard) : ITarget
{
    private string? _machine;

    public Task<Reply> SendAsync(PrintRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Exchange(request));
    }

    public Reply Exchange(PrintRequest request, TerminalDriverSource? driverSource = null)
    {
        var command = TerminalBridge.Command(_machine, request, driverSource);
        var window = new TerminalExchange(command, quickClipboard)
        {
            Owner = Application.Current.Windows.OfType<Window>().FirstOrDefault(item => item.IsActive) ?? owner
        };
        if (window.ShowDialog() != true || window.Result is not { } result)
            return Reply.Fail(UiText.Get("Schimbul cu terminalul a fost închis. Verifică starea dacă ai rulat deja comanda."));
        if (result.Reply.Ok) _machine ??= result.Machine;
        return result.Reply;
    }
}
