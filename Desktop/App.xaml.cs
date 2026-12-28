using System.Windows;

namespace PrintControl;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        UiText.LoadPreference(e.Args);
        MainWindow = new MainWindow(e.Args.Contains("--demo"));
        MainWindow.Show();
    }
}
