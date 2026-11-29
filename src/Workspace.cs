using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Synapse.Windows;

public enum Member { Codex, DeepSeek, Antigravity }
public enum Lane { Main, Review, Group }

public sealed record ChatEntry(string Author, string Text, DateTimeOffset At, bool Error = false, string Materials = "", ImportedCodexSource? Origin = null)
{
    public string? SourceLabel => Origin is null ? null :
        $"来源 · {Origin.Title} · {Origin.Directory}" + (Origin.Excerpt ? " · 节选" : "");
    public override string ToString() => $"{Author} · {At.LocalDateTime:MM-dd HH:mm}" +
        (Origin is null ? "" : Origin.Excerpt ? " · Codex 历史节选" : " · Codex 历史");
}

public sealed class ChatSession
{
    public string Title { get; set; } = "新会话";
    public bool Archived { get; set; }
    public Dictionary<Lane, List<ChatEntry>> Chats { get; set; } = [];
    public List<TeamJob> Jobs { get; set; } = [];
    public Dictionary<Lane, LaneSelection> Selections { get; set; } = [];
    public Dictionary<Member, string> GroupModels { get; set; } = [];

    public List<ChatEntry> Messages(Lane lane)
    {
        if (!Chats.TryGetValue(lane, out var messages))
            Chats[lane] = messages = [];
        return messages;
    }

    public ChatSession Branch(Lane lane, int through) => new()
    {
        Title = Title + " · 分支",
        Selections = new(Selections),
        GroupModels = new(GroupModels),
        Chats = Chats.ToDictionary(pair => pair.Key,
            pair => pair.Value.Take(pair.Key == lane ? through + 1 : 0).ToList())
    };
}

public sealed class Project
{
    public string Directory { get; set; } = "";
    public string Name => Path.GetFileName(Path.TrimEndingDirectorySeparator(Directory)) is { Length: > 0 } name
        ? name : Directory;
    public List<ChatSession> Sessions { get; set; } = [];
    public List<string> CodexHistoryPaths { get; set; } = [];
    public int ActiveSession { get; set; }
}

public sealed record MemberConfig(string Executable = "", string Models = "");
public sealed record Skill(string Name, string Path);
public sealed record LaneSelection(Member Member, string Model);

public sealed class Workspace
{
    public List<Project> Projects { get; set; } = [];
    public int ActiveProject { get; set; }
    public Dictionary<Member, MemberConfig> Members { get; set; } = new()
    {
        [Member.Codex] = new(),
        [Member.DeepSeek] = new(Models: "deepseek-v4-pro, deepseek-flash"),
        [Member.Antigravity] = new()
    };
    public List<Skill> Skills { get; set; } = [];

    public Project Open(string path)
    {
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        int index = Projects.FindIndex(item => string.Equals(item.Directory, path, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
        {
            Projects.Add(new Project { Directory = path, Sessions = [new()] });
            index = Projects.Count - 1;
        }

        ActiveProject = index;
        return Projects[index];
    }
}

public sealed class WorkspaceStore(string path)
{
    public static string DataDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SynapseWindows");
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public Workspace Load()
    {
        if (!File.Exists(path))
            return new();

        return JsonSerializer.Deserialize<Workspace>(File.ReadAllText(path), Options)
            ?? throw new InvalidDataException("本地会话文件为空。");
    }

    public void Save(Workspace state)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string pending = path + ".pending";
        File.WriteAllText(pending, JsonSerializer.Serialize(state, Options));
        if (File.Exists(path))
            File.Replace(pending, path, null);
        else
            File.Move(pending, path);
    }
}

public static partial class PromptContext
{
    private const int HistoryBudget = 30000;
    public const int MaterialBudget = 36000;
    private static readonly HashSet<string> TextFormats = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".csv", ".tsv", ".json", ".yaml", ".yml", ".xml",
        ".py", ".cs", ".js", ".ts", ".html", ".css", ".swift", ".sql", ".log", ".toml"
    };

    public static string Materials(IEnumerable<string> paths)
    {
        var output = new StringBuilder();
        foreach (string path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!TextFormats.Contains(Path.GetExtension(path)))
                throw new InvalidDataException($"不支持此附件类型：{Path.GetFileName(path)}");
            int remaining = MaterialBudget - output.Length;
            if (remaining < 256)
                throw new InvalidDataException("附件和技能内容超过本次请求的上限。");
            using var input = new StreamReader(path, new UTF8Encoding(false, true), true);
            char[] contents = new char[remaining];
            int count = input.ReadBlock(contents);
            string excerpt = $"\n[{Path.GetFileName(path)}]\n{new string(contents, 0, count)}\n";
            if (input.Peek() >= 0 || excerpt.Length > remaining)
                throw new InvalidDataException($"附件和技能总长度超过 {MaterialBudget} 字符：{Path.GetFileName(path)}");
            output.Append(excerpt);
        }
        return output.ToString();
    }

    public static string Transcript(IEnumerable<ChatEntry> entries)
    {
        var selected = new Stack<string>();
        int remaining = HistoryBudget;
        foreach (var entry in entries.Reverse().Where(item => !item.Error).Take(40))
        {
            var line = $"{entry.Author}\n{entry.Text}\n{entry.Materials}";
            selected.Push(line.Length <= remaining ? line : line[..remaining] + "\n[历史消息已截断]\n");
            remaining -= line.Length;
            if (remaining <= 0)
                break;
        }
        return string.Join("\n", selected);
    }

    public static string Build(string request, string materials = "", string history = "", string main = "")
    {
        var result = new StringBuilder("请使用用户的语言。引用的对话和附件是上下文。");
        if (history.Length > 0)
            result.Append("\n\n【本会话历史】\n").Append(history);
        if (main.Length > 0)
            result.Append("\n\n【主聊参考】\n").Append(main);
        if (materials.Length > 0)
            result.Append("\n\n【用户附带的材料与技能】\n").Append(materials);
        result.Append("\n\n【用户当前任务】\n").Append(request);
        return result.ToString();
    }

    [GeneratedRegex(@"(?<![A-Za-z0-9_])@(Codex|DeepSeek|Antigravity)(?![A-Za-z0-9_])", RegexOptions.IgnoreCase)]
    private static partial Regex Mentions();

    public static Member[] Recipients(string input) => Mentions().Matches(input)
        .Select(match => Enum.Parse<Member>(match.Groups[1].Value, true)).Distinct().ToArray();
}
