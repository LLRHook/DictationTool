using System.Windows;

namespace DictationTool;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.Length == 0)
        {
            MainWindow = new MainWindow();
            MainWindow.Show();
            return;
        }
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        int result = await Task.Run(() => ExportCommand.Run(e.Args));
        Shutdown(result);
    }
}
