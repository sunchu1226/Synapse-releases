using System.Threading;
using System.Windows;

namespace Synapse.Windows;

public partial class App : Application
{
    private Mutex? instance;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args is ["--self-test", var report])
        {
            Shutdown(await SmokeTest.RunAsync(report));
            return;
        }

        instance = new Mutex(true, "Local\\SynapseWindowsWorkbench", out bool acquired);
        if (!acquired)
        {
            MessageBox.Show("Synapse Windows 已在运行。", "Synapse Windows");
            Shutdown();
            return;
        }

        try
        {
            new MainWindow().Show();
        }
        catch (Exception error)
        {
            MessageBox.Show(error.Message, "无法打开 Synapse Windows");
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        instance?.Dispose();
        base.OnExit(e);
    }
}
