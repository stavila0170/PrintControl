using System.Windows;
using System.Windows.Markup;

namespace PrintControl;

public partial class LanguageRestartDialog : Window
{
    internal LanguageRestartDialog(bool english)
    {
        InitializeComponent();
        Language = XmlLanguage.GetLanguage(english ? "en" : "ro");
        Title = UiText.Get("Schimbă limba", english);
        RestartMessage.Text = UiText.Get("Limba se schimbă după repornire. Vrei să repornești PrintControl acum?", english);
        RestartNowButton.Content = UiText.Get("Repornește acum", english);
        LaterButton.Content = UiText.Get("Mai târziu", english);
    }

    private void RestartNowClick(object sender, RoutedEventArgs e) => DialogResult = true;
}
