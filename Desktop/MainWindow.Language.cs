using System.IO;
using System.Windows;

namespace PrintControl;

public partial class MainWindow
{
    private void ChangeLanguage(object sender, RoutedEventArgs e)
    {
        try
        {
            UiText.SavePreference(!UiText.IsEnglish);
            var message = UiText.IsEnglish
                ? "Close and reopen PrintControl to switch to Romanian."
                : "Închide și redeschide PrintControl pentru a trece la engleză.";
            MessageBox.Show(this, message, UiText.IsEnglish ? "Language" : "Limbă", MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var message = UiText.IsEnglish
                ? "The language preference could not be saved."
                : "Preferința de limbă nu a putut fi salvată.";
            SetStatus(message, true);
        }
    }
}
