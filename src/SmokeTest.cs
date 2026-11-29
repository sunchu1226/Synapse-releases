using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;

namespace Synapse.Windows;

internal static class SmokeTest
{
    public static async Task<int> RunAsync(string report)
    {
        try
        {
            var messages = new ChatSession();
            messages.Messages(Lane.Main).Add(new("你", "中文材料", DateTimeOffset.Now));
            messages.Messages(Lane.Main).Add(new("Codex", "第二条", DateTimeOffset.Now));
            messages.Messages(Lane.Review).Add(new("DeepSeek", "单独参考", DateTimeOffset.Now));
            var branch = messages.Branch(Lane.Main, 0);
            Require(branch.Messages(Lane.Main).Count == 1 && branch.Messages(Lane.Review).Count == 0, "分支隔离");
            Require(PromptContext.Recipients("@Codex @deepseek @Codex @Antigravity").SequenceEqual(Enum.GetValues<Member>()), "群聊点名");
            Require(PromptContext.Build("复核", main: PromptContext.Transcript(messages.Messages(Lane.Main))).Contains("中文材料"), "辅助讨论上下文");

            string dir = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(report))!, "smoke-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string material = Path.Combine(dir, "SKILL.md");
            File.WriteAllText(material, "每条结论说明证据。");
            Require(PromptContext.Materials([material]).Contains("证据"), "读取技能文件");
            var state = new Workspace();
            state.Open(dir).Sessions.Add(messages);
            var store = new WorkspaceStore(Path.Combine(dir, "workspace.json"));
            store.Save(state);
            store.Save(state);
            Require(store.Load().Projects.Single().Sessions[1].Messages(Lane.Main)[0].Text == "中文材料", "原子保存与重开");

            var project = state.Projects.Single();
            var historicalPath = Path.Combine(dir, "旧工作目录");
            project.CodexHistoryPaths = [historicalPath, historicalPath.ToUpperInvariant()];
            Require(CodexHistory.Roots(project).SequenceEqual([dir, historicalPath]), "旧目录去重与无目录匹配");
            var oldThread = new CodexThread("thread-test", "旧聊天", historicalPath, DateTimeOffset.Now);
            var user = AgentGateway.ParseCodexHistoryMessage(JsonNode.Parse("""
                {"id":"user","type":"userMessage","content":[{"type":"text","text":"历史提问"},{"type":"localImage","path":"image.png"}]}
                """), "turn-test", DateTimeOffset.UnixEpoch)!;
            var answer = AgentGateway.ParseCodexHistoryMessage(JsonNode.Parse("""
                {"id":"answer","type":"agentMessage","text":"只导入选中的历史回答"}
                """), "turn-test", null)!;
            Require(AgentGateway.ParseCodexHistoryMessage(JsonNode.Parse("""
                {"id":"private","type":"reasoning","text":"内部记录"}
                """), "turn-test", null) is null && user.Text == "历史提问", "历史消息筛选");
            var imported = CodexHistory.Import(oldThread, [answer, answer], "选中的历史");
            project.Sessions.Add(imported);
            store.Save(state);
            var reloaded = store.Load().Projects.Single().Sessions.Last().Messages(Lane.Main).Single();
            Require(reloaded.Text == "选中的历史" && reloaded.Origin is { ItemId: "answer", Excerpt: true } &&
                PromptContext.Transcript([reloaded]).Contains("选中的历史"), "节选导入、来源、去重与后续上下文");

            var fake = new FakeAgent();
            var runner = new TeamRunner(fake);
            var job = new TeamJob
            {
                Goal = "检查记录", Planner = Member.Codex,
                Roster = new() { [Member.Codex] = [], [Member.DeepSeek] = ["test"] },
                Steps = TeamRunner.BuildPlan(
                [
                    new() { Owner = Member.Codex, Task = "收集证据" },
                    new() { Owner = Member.DeepSeek, Task = "复核材料", Dependencies = "1" }
                ], [Member.Codex, Member.DeepSeek])
            };
            fake.FailAt = 2;
            try { await runner.RunAsync(job, dir, _ => { }, _ => { }, (_, _, _) => { }, () => { }, default); }
            catch (IOException) { }
            Require(job.Steps[0].Result?.Text == "回复 1" && job.Steps[1].Result is null, "保留已完成步骤");
            fake.FailAt = 0;
            await runner.RunAsync(job, dir, _ => { }, _ => { }, (_, _, _) => { }, () => { }, default);
            Require(fake.Prompts.Count == 4 && fake.Prompts[2].Contains("回复 1") && job.Summary is not null, "依赖交付与继续");
            var planner = new FakeAgent();
            planner.Results.Enqueue("""[{"owner":"DeepSeek","task":"写出两点","dependencies":""}]""");
            planner.Results.Enqueue("test-pro");
            planner.Results.Enqueue("结果");
            planner.Results.Enqueue("汇总");
            var automatic = new TeamJob
            {
                Goal = "自动分工和选模", Planner = Member.Codex, AutoModel = true,
                Roster = new() { [Member.Codex] = [], [Member.DeepSeek] = ["test", "test-pro"] }
            };
            await new TeamRunner(planner).RunAsync(automatic, dir, _ => { }, _ => { }, (_, _, _) => { }, () => { }, default);
            Require(automatic.Steps.Single().Model == "test-pro" && automatic.Summary?.Text == "汇总", "自动分工与模型白名单");

            using var client = new HttpClient(new FakeHttp());
            var gateway = new AgentGateway(state, client, () => "test-key");
            string live = "";
            var completion = await gateway.AskAsync(Member.DeepSeek, "", dir, "中文", false, text => live = text, default);
            Require(completion.Text == "你好" && live == completion.Text && completion.Tokens == 4, "DeepSeek SSE");
            Require((await gateway.BalanceAsync(default)).Contains("CNY 10.50"), "DeepSeek 余额解析");
            var deepseekModels = await gateway.ModelCatalogAsync(Member.DeepSeek, dir, default);
            Require(deepseekModels is [{ Id: "deepseek-v4-pro", Name: "DeepSeek V4 Pro", CanSelect: true }], "DeepSeek 模型目录");
            var agyModels = AgentGateway.ParseAntigravityModels("Fetching available models...\ngemini-4-carbon-high\tGemini 4 Carbon (High)\n");
            Require(agyModels.Any(item => item.Id == "gemini-4-carbon-high" && item.CanSelect) &&
                !agyModels.Any(item => item.Id == "gemini-4-carbon") &&
                agyModels.Any(item => item.Id == "gemini-4-neon" && item.Locked) &&
                AgentGateway.ParseAntigravityModels("not signed in").Length == 0, "Antigravity 目录和锁定状态");
            await RequireError(
                () => new AgentGateway(state, client, () => "").AskAsync(Member.DeepSeek, "", dir, "中文", false, _ => { }, default),
                "配置 DeepSeek API 密钥");
            using var denied = new HttpClient(new FakeHttp(HttpStatusCode.Unauthorized));
            await RequireError(
                () => new AgentGateway(state, denied, () => "test-key").AskAsync(Member.DeepSeek, "", dir, "中文", false, _ => { }, default),
                "HTTP 401");
            using var truncated = new HttpClient(new FakeHttp(Truncated: true));
            await RequireError(
                () => new AgentGateway(state, truncated, () => "test-key").AskAsync(Member.DeepSeek, "", dir, "中文", false, _ => { }, default),
                "完成前断开");

            var local = new AgentGateway(state, client, () => "");
            string quota = AgentGateway.Locate(state, Member.Codex) is null ? "未找到 CLI" : "未取得额度";
            if (AgentGateway.Locate(state, Member.Codex) is not null)
            {
                using var time = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                try { quota = await local.CodexQuotaAsync(dir, time.Token); }
                catch (Exception error) { quota = error.Message; }
            }
            File.WriteAllText(report, $"通过：Codex 历史来源筛选、节选导入与重开、分支隔离、群聊点名、辅助讨论上下文、技能读取、会话重开、依赖交付、失败后继续、自动分工与选模、DeepSeek 模拟 SSE、余额、401、缺少密钥和流中断、DeepSeek 与 Antigravity 模型目录。\nCodex 额度检查：{quota}\n");
            return 0;
        }
        catch (Exception error)
        {
            File.WriteAllText(report, error.ToString());
            return 1;
        }
    }

    private static async Task RequireError(Func<Task> operation, string expected)
    {
        try { await operation(); }
        catch (Exception error) when (error.Message.Contains(expected, StringComparison.Ordinal)) { return; }
        throw new InvalidOperationException("缺少预期错误：" + expected);
    }

    private static void Require(bool condition, string label)
    {
        if (!condition)
            throw new InvalidOperationException("验证失败：" + label);
    }

    private sealed class FakeAgent : IAgentGateway
    {
        public List<string> Prompts { get; } = [];
        public int FailAt { get; set; }
        public Queue<string> Results { get; } = new();
        public Task<AgentReply> AskAsync(Member member, string model, string directory, string prompt,
            bool codexWrite, Action<string> update, CancellationToken cancellation)
        {
            Prompts.Add(prompt);
            if (Prompts.Count == FailAt)
                throw new IOException("模拟暂时失败");
            return Task.FromResult(new AgentReply(Results.TryDequeue(out var reply) ? reply : "回复 " + Prompts.Count));
        }
    }

    private sealed class FakeHttp(HttpStatusCode Status = HttpStatusCode.OK, bool Truncated = false) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Require(request.RequestUri?.Host == "api.deepseek.com" && request.Headers.Authorization?.Parameter == "test-key", "DeepSeek 鉴权");
            if (request.Method == HttpMethod.Get)
            {
                string response = request.RequestUri!.AbsolutePath == "/models"
                    ? """{"data":[{"id":"deepseek-v4-pro","name":"DeepSeek V4 Pro"}]}"""
                    : """{"balance_infos":[{"currency":"CNY","total_balance":"10.50"}]}""";
                return new(HttpStatusCode.OK) { Content = new StringContent(response) };
            }
            string body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Require(body.Contains("deepseek-v4-pro"), "DeepSeek 模型");
            if (Status != HttpStatusCode.OK)
                return new(Status);
            if (Truncated)
                return new(Status) { Content = new StringContent("data: {\"choices\":[{\"delta\":{\"content\":\"未完成\"}}]}\n") };
            return new(Status)
            {
                Content = new StringContent("""
                    data: {"choices":[{"delta":{"content":"你"}}]}

                    data: {"choices":[{"delta":{"content":"好"}}]}

                    data: {"choices":[],"usage":{"total_tokens":4}}

                    data: [DONE]
                    """)
            };
        }
    }
}
