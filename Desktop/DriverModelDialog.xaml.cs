using System.Windows;

namespace PrintControl;

public partial class DriverModelDialog : Window
{
    internal DriverModelDialog(Printer printer, IEnumerable<string> drivers, string? previousResult)
    {
        InitializeComponent();
        QueueName.Text = printer.Name;
        Models.ItemsSource = drivers;
        if (!string.IsNullOrEmpty(previousResult))
        {
            PreviousResult.Text = previousResult;
            PreviousResult.Visibility = Visibility.Visible;
        }
        ContentRendered += (_, _) => Models.Focus();
    }

    internal string Model => Models.Text.Trim();

    private void Accept(object sender, RoutedEventArgs e)
    {
        if (Model.Length is > 0 and <= 512) DialogResult = true;
        else FormError.Text = UiText.Get("Alege sau scrie modelul exact al imprimantei.");
    }
}
