using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Synapse.Windows;

// Dependency numbering follows ProjectTeamRun.assignedPlan in Synapse v1.1.138 (MIT, Houshenglab).
public sealed class Assignment
{
    public Member Owner { get; set; }
    public string Task { get; set; } = "";
    public string Dependencies { get; set; } = "";
    public bool Write { get; set; }
}

public sealed class TeamStep
{
    public Member Owner { get; set; }
    public string Task { get; set; } = "";
    public int[] Inputs { get; set; } = [];
    public bool Write { get; set; }
    public string? Model { get; set; }
    public AgentReply? Result { get; set; }
}

public sealed class TeamJob
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public DateTimeOffset Started { get; set; } = DateTimeOffset.Now;
    public string Goal { get; set; } = "";
    public string Materials { get; set; } = "";
    public List<TeamStep> Steps { get; set; } = [];
    public Member Planner { get; set; }
    public bool AutoModel { get; set; }
    public Dictionary<Member, string[]> Roster { get; set; } = [];
    public AgentReply? Summary { get; set; }
    public string State { get; set; } = "待执行";
    public override string ToString()
    {
        string title = Goal.Length > 75 ? Goal[..75] + "…" : Goal;
        return $"{Started.LocalDateTime:MM-dd HH:mm} · {State} · {title}";
    }
}

public sealed class TeamRunner(IAgentGateway gateway)
{
    public static List<TeamStep> BuildPlan(IEnumerable<Assignment> assignments, IEnumerable<Member> roster)
    {
        var plan = new List<TeamStep>();
        foreach (var assignment in assignments)
        {
            string[] inputs = assignment.Dependencies.Split([',', '，', ' '],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            int[] dependencies = inputs.Select(value => int.TryParse(value, out int index) ? index : -1).ToArray();
            if (string.IsNullOrWhiteSpace(assignment.Task) || !roster.Contains(assignment.Owner) ||
                dependencies.Any(index => index < 1 || index > plan.Count) || dependencies.Distinct().Count() != dependencies.Length)
                throw new InvalidDataException($"步骤 {plan.Count + 1} 需要任务、已配置成员和有效的上游步骤编号。");
            if (assignment.Write && assignment.Owner != Member.Codex)
                throw new InvalidDataException($"步骤 {plan.Count + 1} 的写入选项仅适用于 Codex。");
            plan.Add(new TeamStep { Owner = assignment.Owner, Task = assignment.Task.Trim(), Inputs = dependencies, Write = assignment.Write });
        }

        if (plan.Count is < 1 or > 12)
            throw new InvalidDataException("小队需要 1 至 12 个步骤。");
        return plan;
    }

    public async Task RunAsync(TeamJob job, string directory, Action<string> stage,
        Action<string> live, Action<Member, string, AgentReply> delivery, Action checkpoint,
        CancellationToken cancellation)
    {
        job.State = "执行中";
        checkpoint();
        if (job.Steps.Count == 0)
        {
            stage("正在规划分工");
            string prompt = $"""
                按共同目标给可用成员安排 1 到 5 个步骤。可用成员：{string.Join(", ", job.Roster.Keys)}。
                只返回 JSON 数组，每项包含字符串 owner、字符串 task、字符串 dependencies（用逗号分隔的上游步骤编号，从 1 开始。无依赖时为空）。
                """;
            var plan = await Ask(job, job.Planner, DefaultModel(job, job.Planner), directory,
                PromptContext.Build(prompt + "\n共同目标：" + job.Goal, job.Materials), false, live, cancellation);
            var assignments = JsonSerializer.Deserialize<List<Assignment>>(JsonBody(plan.Text),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true, Converters = { new JsonStringEnumConverter(allowIntegerValues: false) } }) ?? [];
            foreach (var assignment in assignments)
                assignment.Write = false;
            job.Steps = BuildPlan(assignments, job.Roster.Keys);
            checkpoint();
        }

        for (int index = 0; index < job.Steps.Count; index++)
        {
            cancellation.ThrowIfCancellationRequested();
            var step = job.Steps[index];
            if (step.Result is not null)
                continue;
            stage($"步骤 {index + 1}/{job.Steps.Count} · {step.Owner} · {step.Task}");
            if (step.Model is null)
            {
                step.Model = await SelectModelAsync(job, step, directory, cancellation);
                checkpoint();
            }

            string upstream = string.Join("\n\n", step.Inputs.Select(number =>
                $"步骤 {number} · {job.Steps[number - 1].Owner}\n{Clip(job.Steps[number - 1].Result!.Text)}"));
            string prompt = $"共同目标：{job.Goal}\n当前分工：{step.Task}\n\n上游交付：\n{upstream}";
            step.Result = await Ask(job, step.Owner, step.Model, directory,
                PromptContext.Build(prompt, job.Materials), step.Write, live, cancellation);
            delivery(step.Owner, $"步骤 {index + 1} · {step.Task}", step.Result);
            checkpoint();
        }

        if (job.Summary is null)
        {
            stage("小队汇总");
            string outputs = string.Join("\n\n", job.Steps.Select((step, index) =>
                $"步骤 {index + 1} · {step.Owner} · {step.Task}\n{Clip(step.Result!.Text)}"));
            job.Summary = await Ask(job, job.Planner, DefaultModel(job, job.Planner), directory,
                PromptContext.Build($"请汇总交付，列出各成员一致或有分歧的结论与仍需复核的事项。\n共同目标：{job.Goal}\n\n{outputs}"),
                false, live, cancellation);
            delivery(job.Planner, "小队总结", job.Summary);
        }
        job.State = "已完成";
        checkpoint();
    }

    private async Task<string> SelectModelAsync(TeamJob job, TeamStep step, string directory, CancellationToken cancellation)
    {
        string[] models = job.Roster[step.Owner];
        if (!job.AutoModel || models.Length < 2)
            return DefaultModel(job, step.Owner);

        string task = $"为 {step.Owner} 的以下步骤选一个模型。候选：{string.Join(", ", models)}。仅返回模型 ID。\n步骤：{step.Task}";
        var reply = await Ask(job, job.Planner, DefaultModel(job, job.Planner), directory,
            PromptContext.Build(task), false, _ => { }, cancellation);
        string chosen = reply.Text.Trim().Trim('`', '"');
        if (!models.Contains(chosen, StringComparer.Ordinal))
            throw new InvalidDataException($"自动选模返回了候选列表之外的 ID：{chosen}");
        return chosen;
    }

    private Task<AgentReply> Ask(TeamJob job, Member member, string model, string directory,
        string prompt, bool write, Action<string> live, CancellationToken cancellation)
    {
        if (!job.Roster.ContainsKey(member))
            throw new InvalidOperationException($"小队成员 {member} 未配置。");
        return gateway.AskAsync(member, model, directory, prompt, write, live, cancellation);
    }

    private static string DefaultModel(TeamJob job, Member member) => job.Roster[member].FirstOrDefault() ?? "";
    private static string Clip(string text) => text.Length <= 5000 ? text : text[..5000] + "\n[摘要输入已截断]";
    private static string JsonBody(string answer)
    {
        int start = answer.IndexOf('[');
        int end = answer.LastIndexOf(']');
        if (start < 0 || end < start)
            throw new InvalidDataException("规划成员未返回 JSON 分工。可改用手动分工。");
        return answer[start..(end + 1)];
    }
}
