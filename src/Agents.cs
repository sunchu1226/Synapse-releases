using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Synapse.Windows;

public sealed record AgentReply(string Text, int? Tokens = null, string Notice = "");

public interface IAgentGateway
{
    Task<AgentReply> AskAsync(Member member, string model, string directory, string prompt,
        bool codexWrite, Action<string> update, CancellationToken cancellation);
}

public static class LocalSecrets
{
    private static string KeyPath => Path.Combine(WorkspaceStore.DataDirectory, "deepseek.dpapi");
    public static string Read()
    {
        var key = Environment.GetEnvironmentVariable("DEEPSEEK_API_KEY");
        if (!string.IsNullOrWhiteSpace(key))
            return key.Trim();
        return File.Exists(KeyPath)
            ? Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(KeyPath), null, DataProtectionScope.CurrentUser))
            : "";
    }

    public static void Write(string key)
    {
        Directory.CreateDirectory(WorkspaceStore.DataDirectory);
        File.WriteAllBytes(KeyPath, ProtectedData.Protect(Encoding.UTF8.GetBytes(key.Trim()), null,
            DataProtectionScope.CurrentUser));
    }
}

public sealed partial class AgentGateway(Workspace settings, HttpClient http, Func<string> secret) : IAgentGateway
{
    public static string[] Models(Workspace settings, Member member) =>
        settings.Members[member].Models.Split([',', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.Ordinal).ToArray();

    public static string? Locate(Workspace settings, Member member)
    {
        string custom = Environment.ExpandEnvironmentVariables(settings.Members[member].Executable.Trim());
        if (custom.Length > 0)
            return Path.IsPathFullyQualified(custom) && File.Exists(custom) &&
                Path.GetExtension(custom).Equals(".exe", StringComparison.OrdinalIgnoreCase) ? custom : null;

        string name = member == Member.Codex ? "codex.exe" : "agy.exe";
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        List<string> folders = [Path.Combine(home, ".local", "bin"), Path.Combine(local, "agy", "bin")];
        folders.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Select(folder => folder.Trim().Trim('"')).Where(Path.IsPathFullyQualified));
        if (member == Member.Codex)
        {
            string packaged = Path.Combine(local, "OpenAI", "Codex", "bin");
            if (Directory.Exists(packaged))
                folders.AddRange(Directory.EnumerateDirectories(packaged).OrderByDescending(Directory.GetLastWriteTimeUtc));
        }

        return folders.Select(folder => Path.Combine(folder, name)).FirstOrDefault(File.Exists);
    }

    public bool IsConfigured(Member member) => member == Member.DeepSeek
        ? !string.IsNullOrWhiteSpace(secret()) : Locate(settings, member) is not null;

    public Task<AgentReply> AskAsync(Member member, string model, string directory, string prompt,
        bool codexWrite, Action<string> update, CancellationToken cancellation) => member switch
    {
        Member.Codex => CodexAsync(model, directory, prompt, codexWrite, update, cancellation),
        Member.DeepSeek => DeepSeekAsync(model, prompt, update, cancellation),
        Member.Antigravity => AntigravityAsync(model, directory, prompt, update, cancellation),
        _ => throw new ArgumentOutOfRangeException(nameof(member))
    };

    public async Task<AgentReply> ProbeAsync(Member member, string model, CancellationToken cancellation)
    {
        string directory = Path.Combine(WorkspaceStore.DataDirectory, "connection-check");
        Directory.CreateDirectory(directory);
        return await AskAsync(member, model, directory, "Reply with only OK. Do not use tools.",
            false, _ => { }, cancellation);
    }

    private async Task<AgentReply> CodexAsync(string model, string directory, string prompt, bool write,
        Action<string> update, CancellationToken cancellation)
    {
        string cli = Locate(settings, Member.Codex) ?? throw new InvalidOperationException("找不到 codex.exe。请在成员设置中填写路径。");
        List<string> args = ["exec", "--json", "--skip-git-repo-check", "--sandbox", write ? "workspace-write" : "read-only"];
        if (model.Length > 0)
            args.AddRange(["--model", model]);
        args.Add("-");
        var replies = new List<string>();
        string error = "";
        int? tokens = null;
        string notice = await RunCliAsync(cli, args, directory, prompt, item =>
        {
            switch (Value(item, "type"))
            {
                case "item.completed" when Value(item["item"], "type") == "agent_message":
                    string text = Value(item["item"], "text");
                    if (text.Length > 0)
                    {
                        replies.Add(text);
                        update(string.Join("\n\n", replies));
                    }
                    break;
                case "turn.completed":
                    tokens = Count(item["usage"], "input_tokens") + Count(item["usage"], "output_tokens");
                    break;
                case "turn.failed":
                    error = Value(item["error"], "message");
                    if (error.Length == 0)
                        error = "Codex 执行失败。";
                    break;
            }
        }, () => error, cancellation);
        return new(RequireText(string.Join("\n\n", replies)), tokens, PermissionNotice(notice));
    }

    private async Task<AgentReply> AntigravityAsync(string model, string directory, string prompt,
        Action<string> update, CancellationToken cancellation)
    {
        string cli = Locate(settings, Member.Antigravity) ?? throw new InvalidOperationException("找不到 agy.exe。请安装 Antigravity CLI 并登录。");
        List<string> args = ["--input-format", "stream-json", "--output-format", "stream-json", "--mode", "default"];
        if (model.Length > 0)
            args.AddRange(["--model", model]);
        var live = new StringBuilder();
        string response = "";
        string error = "";
        int? tokens = null;
        string payload = JsonSerializer.Serialize(new { @event = "user", message = new { content = prompt } });
        string notice = await RunCliAsync(cli, args, directory, payload + "\n", item =>
        {
            switch (Value(item, "event"))
            {
                case "step_update":
                    string delta = Value(item["step_update"], "text_delta");
                    if (delta.Length > 0)
                        update(live.Append(delta).ToString());
                    break;
                case "result":
                    var result = item["result"];
                    string status = Value(result, "status");
                    if (status == "SUCCESS")
                        response = Value(result, "response");
                    else
                        error = $"Antigravity {status}：{Value(result, "error")}";
                    tokens = Count(result?["usage"], "total_tokens");
                    break;
            }
        }, () => error, cancellation);
        return new(RequireText(response), tokens, PermissionNotice(notice));
    }

    private async Task<AgentReply> DeepSeekAsync(string model, string prompt, Action<string> update,
        CancellationToken cancellation)
    {
        using var request = DeepSeekRequest(HttpMethod.Post, "chat/completions");
        request.Content = JsonContent.Create(new
        {
            model = model.Length == 0 ? "deepseek-v4-pro" : model,
            messages = new[] { new { role = "user", content = prompt } },
            stream = true,
            stream_options = new { include_usage = true }
        });
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
        if (!response.IsSuccessStatusCode)
        {
            string hint = (int)response.StatusCode switch
            {
                400 => "请检查当前模型与请求选项。",
                401 => "请在成员设置更新 API 密钥。",
                402 => "API 账户余额不足。",
                429 => "请求过于频繁，请稍后重试。",
                _ => "请检查网络或稍后重试。"
            };
            throw new InvalidOperationException($"DeepSeek HTTP {(int)response.StatusCode}。{hint}");
        }
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cancellation));
        var answer = new StringBuilder();
        int? tokens = null;
        string notice = "";
        while (await reader.ReadLineAsync(cancellation) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal))
                continue;
            string payload = line[5..].Trim();
            if (payload == "[DONE]")
                return new(RequireText(answer.ToString()), tokens, notice);

            var root = JsonNode.Parse(payload);
            if (root?["error"] is { } error)
                throw new InvalidOperationException("DeepSeek：" + Value(error, "message"));
            tokens = Count(root?["usage"], "total_tokens") ?? tokens;
            if (root?["choices"] is JsonArray { Count: > 0 } choices)
            {
                if (Value(choices[0], "finish_reason") == "length")
                    notice = "DeepSeek 已达到生成长度上限。";
                if (Value(choices[0]?["delta"], "content") is { Length: > 0 } text)
                    update(answer.Append(text).ToString());
            }
        }
        throw new IOException("DeepSeek 响应在完成前断开。");
    }

    private HttpRequestMessage DeepSeekRequest(HttpMethod method, string path)
    {
        string key = secret();
        if (string.IsNullOrWhiteSpace(key))
            throw new InvalidOperationException("请在成员设置中配置 DeepSeek API 密钥。");
        return new(method, "https://api.deepseek.com/" + path)
        {
            Headers = { Authorization = new AuthenticationHeaderValue("Bearer", key) }
        };
    }

    public async Task<string> BalanceAsync(CancellationToken cancellation)
    {
        if (!IsConfigured(Member.DeepSeek))
            return "DeepSeek · 待配置 API 密钥";
        using var request = DeepSeekRequest(HttpMethod.Get, "user/balance");
        using var response = await http.SendAsync(request, cancellation);
        if (!response.IsSuccessStatusCode)
            return $"DeepSeek · HTTP {(int)response.StatusCode}";
        var payload = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellation));
        return payload?["balance_infos"] is JsonArray { Count: > 0 } balances
            ? string.Join("\n", balances.Select(item => $"DeepSeek · {Value(item, "currency")} {Value(item, "total_balance")}"))
            : "DeepSeek · 服务未返回余额";
    }

    private static Process StartCli(string executable, IEnumerable<string> arguments, string directory)
    {
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = directory,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        info.Environment.Remove("DEEPSEEK_API_KEY");
        foreach (string argument in arguments)
            info.ArgumentList.Add(argument);
        return Process.Start(info) ?? throw new InvalidOperationException("无法启动成员 CLI。");
    }

    private static async Task<string> RunCliAsync(string executable, IEnumerable<string> arguments, string directory,
        string input, Action<JsonNode> receive, Func<string> protocolError, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        using var process = StartCli(executable, arguments, directory);
        using var registration = cancellation.Register(() => Stop(process));
        var stderr = process.StandardError.ReadToEndAsync();
        var writer = WriteInputAsync(process, input, cancellation);
        try
        {
            while (await process.StandardOutput.ReadLineAsync(cancellation) is { } line)
            {
                if (line.StartsWith('{') && JsonNode.Parse(line) is { } item)
                    receive(item);
            }

            await process.WaitForExitAsync(cancellation);
            string diagnostic = await stderr;
            string error = protocolError();
            if (process.ExitCode != 0 || error.Length > 0)
                throw new InvalidOperationException(error.Length > 0 ? error : $"CLI 退出码 {process.ExitCode}\n{Tail(diagnostic)}");
            await writer;
            return diagnostic;
        }
        finally
        {
            Stop(process);
            await process.WaitForExitAsync();
            try { await writer; }
            catch (Exception error) when (error is IOException or OperationCanceledException) { }
            await stderr;
        }
    }

    private static async Task WriteInputAsync(Process process, string input, CancellationToken cancellation)
    {
        using var writer = process.StandardInput;
        await writer.WriteAsync(input.AsMemory(), cancellation);
        await writer.FlushAsync(cancellation);
    }

    private static void Stop(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    private static string Tail(string text) => text.Length <= 1800 ? text.Trim() : text[^1800..].Trim();
    private static string PermissionNotice(string text) => string.Join("\n",
        text.Split('\n').Where(line => line.Contains("permission", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("denied", StringComparison.OrdinalIgnoreCase)).Take(5).Select(Tail));
    private static string RequireText(string text) => !string.IsNullOrWhiteSpace(text)
        ? text : throw new InvalidOperationException("成员没有返回可显示的正文。");
    private static string Value(JsonNode? node, string key) => node?[key] is JsonValue value &&
        value.TryGetValue<string>(out var text) ? text : "";
    private static int? Count(JsonNode? node, string key) => node?[key] is JsonValue value &&
        value.TryGetValue<int>(out var number) ? number : null;
}
