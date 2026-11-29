using System.ComponentModel;
using System.IO;
using System.Text.Json.Nodes;

namespace Synapse.Windows;

internal sealed record CodexThread(string Id, string Title, string Directory, DateTimeOffset Updated)
{
    public string UpdatedText => Updated == DateTimeOffset.UnixEpoch ? "" : Updated.LocalDateTime.ToString("yyyy-MM-dd HH:mm");
}
internal sealed record CodexThreadPage(CodexThread[] Chats, string? Cursor);

internal sealed class CodexHistoryMessage(string id, string turnId, string author, string text, DateTimeOffset? time)
    : INotifyPropertyChanged
{
    private bool included;
    public event PropertyChangedEventHandler? PropertyChanged;
    public string Id { get; } = id;
    public string TurnId { get; } = turnId;
    public string Author { get; } = author;
    public string Text { get; } = text;
    public DateTimeOffset? Time { get; } = time;
    public bool Included
    {
        get => included;
        set
        {
            if (included == value)
                return;
            included = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Included)));
        }
    }
    public string Preview => Text.Length <= 110 ? Text.ReplaceLineEndings(" ") : Text[..110].ReplaceLineEndings(" ") + "…";
}
internal sealed record CodexMessagePage(CodexHistoryMessage[] Messages, string? Cursor, bool TurnPaging = false);
public sealed record ImportedCodexSource(string ThreadId, string TurnId, string ItemId, string Title, string Directory,
    DateTimeOffset? OriginalTime, bool Excerpt);

internal static class CodexHistory
{
    public static string NormalizeDirectory(string value)
    {
        string trimmed = value.Trim().Trim('"');
        if (trimmed.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            trimmed = @"\\" + trimmed[8..];
        else if (trimmed.StartsWith(@"\\?\", StringComparison.Ordinal))
            trimmed = trimmed[4..];
        if (!Path.IsPathFullyQualified(trimmed))
            throw new InvalidDataException($"请输入历史工作目录的完整路径：{value}");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
    }

    public static string[] Roots(Project project) => project.CodexHistoryPaths.Prepend(project.Directory)
        .Select(NormalizeDirectory).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    public static ChatSession Import(CodexThread thread, IEnumerable<CodexHistoryMessage> selection, string? excerpt = null)
    {
        var sources = selection.DistinctBy(message => message.Id).ToArray();
        if (sources.Length == 0 || (excerpt is not null && sources.Length != 1))
            throw new InvalidOperationException("请先选择要导入的消息。");

        var entries = sources.Select(message => new ChatEntry(message.Author, excerpt ?? message.Text,
            message.Time ?? thread.Updated, Origin: new ImportedCodexSource(thread.Id, message.TurnId, message.Id,
                thread.Title, thread.Directory, message.Time, excerpt is not null))).ToList();
        return new ChatSession
        {
            Title = thread.Title + " · Codex 导入",
            Chats = new() { [Lane.Main] = entries }
        };
    }
}

public sealed partial class AgentGateway
{
    internal async Task<CodexThreadPage> ListCodexHistoryAsync(string[] directories, bool archived, string? cursor,
        string search, CancellationToken token)
    {
        var result = await CodexRpcAsync(Environment.SystemDirectory, "thread/list", new JsonObject
        {
            ["cwd"] = new JsonArray(directories.Select(item => (JsonNode?)JsonValue.Create(item)).ToArray()),
            ["currentAccountOnly"] = true, ["archived"] = archived, ["cursor"] = cursor,
            ["limit"] = 40, ["sortKey"] = "updated_at", ["modelProviders"] = new JsonArray(),
            ["searchTerm"] = search.Length == 0 ? null : search
        }, token);
        var paths = new HashSet<string>(directories, StringComparer.OrdinalIgnoreCase);
        var chats = (result["data"] as JsonArray ?? throw new InvalidDataException("Codex 未返回聊天目录。")).OfType<JsonObject>()
            .Select(item =>
            {
                string id = Value(item, "id"), directory = Value(item, "cwd"), title = Value(item, "name");
                if (id.Length == 0 || directory.Length == 0 || !paths.Contains(CodexHistory.NormalizeDirectory(directory)))
                    return null;
                if (title.Length == 0)
                {
                    string preview = Value(item, "preview").Trim();
                    title = preview.Length == 0 ? "未命名 Codex 聊天" :
                        preview.Length <= 85 ? preview : preview[..85] + "…";
                }
                return new CodexThread(id, title.ReplaceLineEndings(" "), directory,
                    Timestamp(item, "updatedAt", false) ?? Timestamp(item, "createdAt", false) ?? DateTimeOffset.UnixEpoch);
            }).OfType<CodexThread>().ToArray();

        return new(chats, Cursor(result));
    }

    internal async Task<CodexMessagePage> ReadCodexHistoryAsync(CodexThread thread, string? cursor,
        bool turnPaging, CancellationToken token)
    {
        try
        {
            if (!turnPaging)
            {
                var request = new JsonObject
                {
                    ["threadId"] = thread.Id, ["cursor"] = cursor, ["limit"] = 75, ["sortDirection"] = "desc"
                };
                var result = await CodexRpcAsync(Environment.SystemDirectory, "thread/items/list", request, token);
                var items = (result["data"] as JsonArray ?? throw new InvalidDataException("Codex 未返回历史项目。"))
                    .OfType<JsonObject>().Select(row => ParseCodexHistoryMessage(row["item"], Value(row, "turnId"),
                        Timestamp(row, "startedAtMs", true) ?? Timestamp(row, "completedAtMs", true)))
                    .OfType<CodexHistoryMessage>().ToArray();
                return new(items, Cursor(result));
            }
        }
        catch (CodexRpcFailure failure) when (cursor is null && failure.Unsupported)
        {
            // Older local stores can expose turns even when item-level paging is unavailable.
        }

        try
        {
            var result = await CodexRpcAsync(Environment.SystemDirectory, "thread/turns/list", new JsonObject
            {
                ["threadId"] = thread.Id, ["cursor"] = cursor, ["limit"] = 8,
                ["sortDirection"] = "desc", ["itemsView"] = "full"
            }, token);
            var turns = result["data"] as JsonArray ?? throw new InvalidDataException("Codex 未返回历史回合。");
            return new(ParseTurns(turns, false), Cursor(result), true);
        }
        catch (CodexRpcFailure failure) when (cursor is null && failure.Unsupported)
        {
            var result = await CodexRpcAsync(Environment.SystemDirectory, "thread/read", new JsonObject
            {
                ["threadId"] = thread.Id, ["includeTurns"] = true
            }, token);
            var turns = result["thread"]?["turns"] as JsonArray ?? throw new InvalidDataException("Codex 未返回旧记录。");
            return new(ParseTurns(turns, true), null, true);
        }
    }

    private static CodexHistoryMessage[] ParseTurns(JsonArray turns, bool oldestFirst)
    {
        IEnumerable<JsonObject> ordered = turns.OfType<JsonObject>();
        if (oldestFirst)
            ordered = ordered.Reverse();
        return ordered.SelectMany(turn => (turn["items"] as JsonArray ?? []).Reverse()
            .Select(item => ParseCodexHistoryMessage(item, Value(turn, "id"), Timestamp(turn, "startedAt", false))))
            .OfType<CodexHistoryMessage>().ToArray();
    }

    internal static CodexHistoryMessage? ParseCodexHistoryMessage(JsonNode? item, string turnId, DateTimeOffset? time)
    {
        string id = Value(item, "id");
        if (id.Length == 0)
            return null;
        string? author = null;
        string text = "";
        switch (Value(item, "type"))
        {
            case "userMessage" when item is JsonObject user && user["content"] is JsonArray parts:
                author = "你";
                text = string.Join("\n", parts.Where(part => Value(part, "type") == "text")
                    .Select(part => Value(part, "text")));
                break;
            case "agentMessage":
                author = "Codex";
                text = Value(item, "text");
                break;
        }
        return author is null || string.IsNullOrWhiteSpace(text) ? null :
            new(id, turnId, author, text, Timestamp(item, "startedAtMs", true) ?? time);
    }

    private static string? Cursor(JsonNode result) => Value(result, "nextCursor") is { Length: > 0 } cursor ? cursor : null;

    private static DateTimeOffset? Timestamp(JsonNode? node, string key, bool milliseconds)
    {
        if (node?[key] is not JsonValue value || !value.TryGetValue<long>(out long number))
            return null;
        try { return milliseconds ? DateTimeOffset.FromUnixTimeMilliseconds(number) : DateTimeOffset.FromUnixTimeSeconds(number); }
        catch (ArgumentOutOfRangeException) { return null; }
    }
}

internal sealed class CodexRpcFailure(string method, int? code, string detail)
    : InvalidOperationException($"Codex {method}：{detail}")
{
    public bool Unsupported => code == -32601 || detail.Contains("not support", StringComparison.OrdinalIgnoreCase) ||
        detail.Contains("unknown method", StringComparison.OrdinalIgnoreCase);
}
