using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;

namespace PrintControl;

public partial class MainWindow
{
    private bool _preferredEnglish;

    private void InitializeLanguagePicker()
    {
        _preferredEnglish = UiText.IsEnglish;
        LanguagePicker.SelectedItem = _preferredEnglish ? EnglishLanguage : RomanianLanguage;
        LanguagePicker.SelectionChanged += (_, _) => ApplyLanguageSelection();
        LanguagePicker.DropDownClosed += (_, _) => ApplyLanguageSelection();
    }

    private void ApplyLanguageSelection()
    {
        if (LanguagePicker.IsDropDownOpen || LanguagePicker.SelectedItem is null) return;
        var english = LanguagePicker.SelectedItem == EnglishLanguage;
        if (english == _preferredEnglish) return;

        try
        {
            UiText.SavePreference(english);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LanguagePicker.SelectedItem = _preferredEnglish ? EnglishLanguage : RomanianLanguage;
            SetStatus(UiText.Get("Preferința de limbă nu a putut fi salvată."), true);
            return;
        }

        _preferredEnglish = english;
        var restartRequired = english != UiText.IsEnglish;
        LanguageNotice.Visibility = restartRequired ? Visibility.Visible : Visibility.Collapsed;
        if (!restartRequired) return;

        var choice = WithMeshDirectoryPaused(() => MessageBox.Show(this,
            UiText.Get("Limba se schimbă după repornire. Vrei să repornești PrintControl acum?"),
            UiText.Get("Schimbă limba"), MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No));
        if (choice == MessageBoxResult.Yes) RestartForLanguageChange();
    }

    private void RestartForLanguageChange()
    {
        try
        {
            var executable = Environment.ProcessPath ?? throw new InvalidOperationException();
            var start = CreateRestartInfo(executable, Environment.GetCommandLineArgs());
            using var process = Process.Start(start) ?? throw new InvalidOperationException();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            SetStatus(UiText.Get("PrintControl nu a putut reporni. Limba se va schimba la următoarea pornire."), true);
            return;
        }

        Application.Current.Shutdown();
    }

    internal static ProcessStartInfo CreateRestartInfo(string executable, string[] arguments)
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = false };
        if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(arguments[0]);

        foreach (var argument in arguments.Skip(1))
            if (!UiText.IsLanguageOverride(argument)) start.ArgumentList.Add(argument);

        return start;
    }
}
