using System.Windows;
using AgentMonitor.Core;

namespace AgentMonitor.Desktop;

public partial class App : Application
{
    private TaskFiles? temporary;
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        temporary = new TaskFiles("desktop");
        DispatcherUnhandledException += (_, exception) =>
        {
            MessageBox.Show(exception.Exception.Message, "AgentMonitor", MessageBoxButton.OK, MessageBoxImage.Error);
            exception.Handled = true;
        };
        new MainWindow().Show();
    }
    protected override void OnExit(ExitEventArgs e) { temporary?.Dispose(); base.OnExit(e); }
}
