using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Synapse.Windows;

public sealed partial class AgentGateway
{
    public async Task<string> CodexQuotaAsync(string directory, CancellationToken cancellation)
    {
        if (Locate(settings, Member.Codex) is null)
            return "Codex · 待配置 CLI";

        var reply = await CodexRpcAsync(directory, "account/rateLimits/read", new JsonObject(), cancellation);
        var limits = reply["rateLimits"];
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

    private async Task<JsonNode> CodexRpcAsync(string directory, string method, JsonObject parameters,
        CancellationToken cancellation)
    {
        string cli = Locate(settings, Member.Codex) ?? throw new InvalidOperationException("找不到已安装的 codex.exe。");
        cancellation.ThrowIfCancellationRequested();
        using var process = StartCli(cli, ["app-server"], directory);
        using var registration = cancellation.Register(() => Stop(process));
        var stderr = process.StandardError.ReadToEndAsync();
        var input = process.StandardInput;

        async Task<JsonNode> Exchange(string operation, JsonObject args, int id)
        {
            string payload = JsonSerializer.Serialize(new { id, method = operation, @params = args });
            await input.WriteLineAsync(payload.AsMemory(), cancellation);
            await input.FlushAsync(cancellation);
            while (await process.StandardOutput.ReadLineAsync(cancellation) is { } line)
            {
                if (!line.StartsWith('{') || JsonNode.Parse(line) is not { } message || Count(message, "id") != id)
                    continue;
                if (message["error"] is { } error)
                    throw new CodexRpcFailure(operation, Count(error, "code"), Value(error, "message"));
                return message["result"] ?? throw new InvalidDataException($"Codex {operation} 没有返回结果。");
            }
            cancellation.ThrowIfCancellationRequested();
            throw new IOException($"Codex app-server 未完成 {operation}。");
        }

        try
        {
            await Exchange("initialize", new JsonObject
            {
                ["clientInfo"] = new JsonObject { ["name"] = "synapse-windows", ["version"] = "0.3.0" }
            }, 1);
            await input.WriteLineAsync("""{"method":"initialized","params":{}}""".AsMemory(), cancellation);
            return await Exchange(method, parameters, 2);
        }
        finally
        {
            Stop(process);
            await process.WaitForExitAsync();
            await stderr;
        }
    }
}
