using System.Threading;
using System.IO;
using System.Net.Http;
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

        if (e.Args is [var operation, var provider, var output] &&
            operation is "--check-provider" or "--check-models" &&
            Enum.TryParse<Member>(provider, true, out var member) && Enum.IsDefined(member))
        {
            Shutdown(await ProbeAsync(member, output, operation == "--check-models"));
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

    private static async Task<int> ProbeAsync(Member member, string output, bool listModels)
    {
        try
        {
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(75));
            var workspace = new WorkspaceStore(Path.Combine(WorkspaceStore.DataDirectory, "workspace.json")).Load();
            var gateway = new AgentGateway(workspace, http, LocalSecrets.Read);
            var text = listModels
                ? string.Join("\n", (await gateway.ModelCatalogAsync(member, WorkspaceStore.DataDirectory, timeout.Token))
                    .Select(item => $"{item.Id}\t{item.Label}"))
                : (await gateway.ProbeAsync(member, "", timeout.Token)).Text.Trim();
            File.WriteAllText(output, $"{member}\n{text}");
            return 0;
        }
        catch (Exception error)
        {
            File.WriteAllText(output, $"{member} · {error.Message}");
            return 1;
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        instance?.Dispose();
        base.OnExit(e);
    }
}
