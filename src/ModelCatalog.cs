using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Synapse.Windows;

public sealed record ModelOption(string Id, string Name, bool Locked = false)
{
    public string Label => Locked ? $"{Name} · 已锁定" : Name;
    public bool CanSelect => !Locked;
    public string Detail => Locked ? "Google 已公开此模型，当前账户的 CLI 未开放。" :
        Id.Length > 0 ? Id : "使用服务当前的默认配置。";
}

public sealed partial class AgentGateway
{
    public async Task<ModelOption[]> ModelCatalogAsync(Member member, string directory, CancellationToken token)
    {
        var items = member switch
        {
            Member.Codex => await CodexModelsAsync(directory, token),
            Member.DeepSeek => await DeepSeekModelsAsync(token),
            Member.Antigravity => await AntigravityModelsAsync(directory, token),
            _ => throw new ArgumentOutOfRangeException(nameof(member))
        };
        if (items.Length == 0)
            throw new InvalidDataException($"{member} 未返回可用模型。");
        return items.DistinctBy(item => item.Id, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private async Task<ModelOption[]> CodexModelsAsync(string directory, CancellationToken token)
    {
        var models = new List<ModelOption>();
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string cursor = "";
        do
        {
            var data = await CodexRpcAsync(directory, "model/list", new JsonObject
            {
                ["includeHidden"] = false, ["limit"] = 100, ["cursor"] = cursor.Length == 0 ? null : cursor
            }, token);
            if (data["data"] is not JsonArray list)
                throw new InvalidDataException("Codex 返回的模型目录格式无法识别。");
            models.AddRange(ParseModels(list, "model", "displayName"));
            cursor = Value(data, "nextCursor");
        }
        while (cursor.Length > 0 && cursors.Add(cursor));
        return models.ToArray();
    }

    private async Task<ModelOption[]> DeepSeekModelsAsync(CancellationToken token)
    {
        using var request = DeepSeekRequest(HttpMethod.Get, "models");
        using var response = await http.SendAsync(request, token);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException((int)response.StatusCode == 401
                ? "DeepSeek 拒绝了 API 密钥（HTTP 401）。"
                : $"DeepSeek 模型列表请求失败（HTTP {(int)response.StatusCode}）。");
        var payload = JsonNode.Parse(await response.Content.ReadAsStringAsync(token));
        return payload?["data"] is JsonArray list
            ? ParseModels(list, "id", "name").ToArray()
            : throw new InvalidDataException("DeepSeek 返回的模型目录格式无法识别。");
    }

    private static IEnumerable<ModelOption> ParseModels(JsonArray list, string idField, string nameField)
    {
        foreach (var item in list.OfType<JsonObject>())
        {
            if (item["hidden"] is JsonValue hidden && hidden.TryGetValue<bool>(out bool hide) && hide)
                continue;
            if (Value(item, idField) is not { Length: > 0 } id)
                continue;
            string name = Value(item, nameField);
            yield return new ModelOption(id, name.Length > 0 ? name : id);
        }
    }

    private async Task<ModelOption[]> AntigravityModelsAsync(string directory, CancellationToken token)
    {
        string cli = Locate(settings, Member.Antigravity) ?? throw new InvalidOperationException("找不到已安装的 agy.exe。");
        token.ThrowIfCancellationRequested();
        using var process = StartCli(cli, ["models"], directory);
        using var registration = token.Register(() => Stop(process));
        var diagnostic = process.StandardError.ReadToEndAsync();
        process.StandardInput.Close();
        string output = await process.StandardOutput.ReadToEndAsync(token);
        await process.WaitForExitAsync(token);
        string error = await diagnostic;
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Antigravity 模型列表查询失败（退出码 {process.ExitCode}）。\n{Tail(error)}");
        return ParseAntigravityModels(output);
    }

    internal static ModelOption[] ParseAntigravityModels(string output)
    {
        var options = new Dictionary<string, ModelOption>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in output.Split('\n'))
        {
            var columns = Regex.Split(line.Trim(), @"\t+| {2,}",  RegexOptions.None);
            if (columns.Length < 2 || !Regex.IsMatch(columns[0], @"^[a-z0-9][a-z0-9._-]*$"))
                continue;
            string name = columns[1].Trim();
            bool locked = Regex.IsMatch(string.Join(" ", columns.Skip(1)),
                @"\blocked\b|\bunavailable\b|requires.*(?:upgrade|plan|subscription)", RegexOptions.IgnoreCase);
            options[columns[0]] = new(columns[0], name.Length > 0 ? name : columns[0], locked);
        }

        // A failed or unauthenticated query does not establish that a model is locked.
        if (options.Count == 0)
            return [];

        // Google publishes plan-gated models that the logged-in CLI omits from `agy models`.
        (string Id, string Name)[] published =
        [
            ("gemini-4-neon", "Gemini 4 Neon"),
            ("gemini-4-carbon", "Gemini 4 Carbon"),
            ("gemini-4-argon", "Gemini 4 Argon"),
            ("gemini-3.7-flash", "Gemini 3.7 Flash"),
            ("gemini-3.6-flash", "Gemini 3.6 Flash"),
            ("gemini-3.1-pro", "Gemini 3.1 Pro"),
            ("gemini-pro-orchestrator-neon", "Orchestrator · Neon"),
            ("gemini-pro-orchestrator", "Orchestrator · Carbon"),
            ("gemini-pro-orchestrator-argon", "Orchestrator · Argon"),
            ("claude-sonnet-5-5", "Claude Sonnet 5.5 (Thinking)"),
            ("claude-opus-5-5", "Claude Opus 5.5 (Thinking)")
        ];
        foreach (var (id, name) in published)
        {
            bool isOrchestrator = id.StartsWith("gemini-pro-orchestrator", StringComparison.Ordinal);
            bool listed = options.Keys.Any(key => key.Equals(id, StringComparison.OrdinalIgnoreCase) ||
                (!isOrchestrator && key.StartsWith(id + "-", StringComparison.OrdinalIgnoreCase)));
            if (!listed)
                options.Add(id, new(id, name, Locked: true));
        }

        return options.Values.OrderBy(option => option.Locked).ToArray();
    }
}
