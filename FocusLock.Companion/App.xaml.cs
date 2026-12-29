using System.Windows;

namespace FocusLock.Companion;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var startMinimized = e.Args.Any(arg =>
            string.Equals(arg, "--minimized", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(arg, "--tray", StringComparison.OrdinalIgnoreCase));

        var window = new MainWindow(startMinimized);
        MainWindow = window;

        if (startMinimized)
        {
            _ = window.InitializeAsync();
        }
        else
        {
            window.Show();
        }
    }
}
