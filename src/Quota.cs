using System.IO;
using System.Text.Json.Nodes;

namespace Synapse.Windows;

public sealed partial class AgentGateway
{
    public async Task<string> CodexQuotaAsync(string directory, CancellationToken cancellation)
    {
        string? cli = Locate(settings, Member.Codex);
        if (cli is null)
            return "Codex · 待配置 CLI";
        cancellation.ThrowIfCancellationRequested();
        using var process = StartCli(cli, ["app-server"], directory);
        using var registration = cancellation.Register(() => Stop(process));
        var stderr = process.StandardError.ReadToEndAsync();
        var input = process.StandardInput;
        async Task<JsonNode> Exchange(string request, int id)
        {
            await input.WriteLineAsync(request);
            await input.FlushAsync(cancellation);
            while (await process.StandardOutput.ReadLineAsync(cancellation) is { } line)
            {
                var json = JsonNode.Parse(line);
                if (json is not null && Count(json, "id") == id)
                    return json;
            }
            cancellation.ThrowIfCancellationRequested();
            throw new IOException("Codex app-server 在返回额度前退出。");
        }

        try
        {
            var init = await Exchange("""{"id":1,"method":"initialize","params":{"clientInfo":{"name":"synapse-windows","version":"0.1.0"}}}""", 1);
            if (init["error"] is not null)
                return "Codex · CLI 初始化失败";
            await input.WriteLineAsync("""{"method":"initialized","params":{}}""");
            var reply = await Exchange("""{"id":2,"method":"account/rateLimits/read","params":{}}""", 2);
            var limits = reply["result"]?["rateLimits"];
            var windows = new List<string>();
            foreach (string window in new[] { "primary", "secondary" })
            {
                var limit = limits?[window];
                if (limit?["usedPercent"] is not JsonValue used || !used.TryGetValue<double>(out double percent))
                    continue;
                string reset = limit["resetsAt"] is JsonValue timestamp && timestamp.TryGetValue<long>(out long unix)
                    ? $" · {DateTimeOffset.FromUnixTimeSeconds(unix).LocalDateTime:MM-dd HH:mm} 重置" : "";
                string label = Count(limit, "windowDurationMins") is int minutes ? $"{minutes / 60.0:g} 小时窗口" : window;
                windows.Add($"Codex · {label}剩余 {Math.Clamp(100 - percent, 0, 100):0.#}%{reset}");
            }
            return windows.Count == 0 ? "Codex · 服务未返回额度" : string.Join("\n", windows);
        }
        finally
        {
            Stop(process);
            await process.WaitForExitAsync();
            await stderr;
        }
    }
}
