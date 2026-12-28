using System.Windows;

namespace PrintControl;

public partial class SharedPrinterNameDialog : Window
{
    public SharedPrinterNameDialog(string host, string printer, string suggestedName)
    {
        InitializeComponent();
        TargetText.Text = $"{printer} pe {host}";
        ShareNameBox.Text = suggestedName;
        ShareNameBox.SelectAll();
    }

    public string ShareName => ShareNameBox.Text.Trim();

    private void ConfirmClick(object sender, RoutedEventArgs e)
    {
        if (!SharedPrinting.ValidShareName(ShareName))
        {
            ValidationText.Text = UiText.Get("Introdu un nume de partajare valid, de până la 80 de caractere.");
            return;
        }
        DialogResult = true;
    }
}
