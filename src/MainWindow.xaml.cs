using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;

namespace Synapse.Windows;

public partial class MainWindow : Window
{
    private readonly WorkspaceStore store = new(Path.Combine(WorkspaceStore.DataDirectory, "workspace.json"));
    private readonly Workspace workspace;
    private readonly AgentGateway gateway;
    private readonly TeamRunner teamRunner;
    private readonly List<string> attachments = [];
    private readonly HashSet<string> activeSkills = new(StringComparer.OrdinalIgnoreCase);
    private readonly ObservableCollection<ChatEntry> displayed = [];
    private readonly Dictionary<Member, ChatEntry> pending = [];
    private CancellationTokenSource? run;
    private bool refreshing;
    private bool loadingSelection;
    private readonly Dictionary<Member, ModelOption[]> catalogs = [];
    private readonly Dictionary<Member, string> catalogErrors = [];
    private readonly Dictionary<Member, int> catalogRequests = [];
    private int catalogRequestId;
    private Member groupEditor = Member.Codex;
    private CancellationTokenSource? historyScan;
    private Member[] Members => Enum.GetValues<Member>();

    private Project? CurrentProject => Projects.SelectedItem as Project;
    private ChatSession? CurrentSession => Sessions.SelectedItem as ChatSession;
    private Lane CurrentLane => (Lane)Math.Max(0, Lanes.SelectedIndex);
    private Member CurrentMember => Agent.SelectedItem is Member member ? member : Member.Codex;
    private string CurrentModel => Model.SelectedItem is ModelOption { CanSelect: true } option ? option.Id : "";

    public MainWindow()
    {
        workspace = store.Load();
        gateway = new(workspace, new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(90) }, LocalSecrets.Read);
        teamRunner = new(gateway);
        foreach (var job in workspace.Projects.SelectMany(project => project.Sessions).SelectMany(session => session.Jobs))
        {
            if (job.State == "执行中")
                job.State = "上次运行中断";
        }

        InitializeComponent();
        Transcript.ItemsSource = displayed;
        Agent.ItemsSource = Members;
        Agent.SelectedIndex = 0;
        RefreshProjects();
        Loaded += async (_, _) => await Task.WhenAll(Members.Select(member => RefreshCatalogAsync(member))
            .Append(RefreshCodexHistoryStatusAsync()));
        Closed += (_, _) => historyScan?.Cancel();
        Closing += (_, e) =>
        {
            if (run is null)
                return;
            e.Cancel = true;
            run.Cancel();
            Status.Text = "正在停止任务。完成后可关闭窗口。";
        };
    }

    private void RefreshProjects()
    {
        refreshing = true;
        Projects.ItemsSource = null;
        Projects.ItemsSource = workspace.Projects;
        Projects.SelectedIndex = workspace.Projects.Count > 0
            ? Math.Clamp(workspace.ActiveProject, 0, workspace.Projects.Count - 1) : -1;
        refreshing = false;
        RefreshSessions();
    }

    private void RefreshSessions(ChatSession? preferred = null)
    {
        refreshing = true;
        Sessions.ItemsSource = null;
        if (CurrentProject is { } project)
        {
            var visible = project.Sessions.Where(item => item.Archived == (Archived.IsChecked == true)).ToList();
            Sessions.ItemsSource = visible;
            var last = project.Sessions.ElementAtOrDefault(project.ActiveSession);
            var target = preferred ?? last;
            Sessions.SelectedItem = target is not null && visible.Contains(target) ? target : visible.FirstOrDefault();
        }
        refreshing = false;
        ShowConversation();
    }

    private void ShowConversation()
    {
        if (Transcript is null || EmptyTranscript is null || Composer is null || Status is null)
            return;
        TitleText.Text = CurrentSession?.Title ?? CurrentProject?.Name ?? "打开一个项目";
        DirectoryText.Text = CurrentProject?.Directory ?? "";
        DirectoryText.ToolTip = DirectoryText.Text;
        Archive.Content = CurrentSession?.Archived == true ? "恢复归档" : "归档";
        bool group = CurrentLane == Lane.Group;
        RestoreLaneSelection();
        MainContext.Visibility = CurrentLane == Lane.Review ? Visibility.Visible : Visibility.Collapsed;
        MainContextChanged(this, new RoutedEventArgs());
        CodexWrite.Visibility = CurrentLane == Lane.Main && CurrentMember == Member.Codex
            ? Visibility.Visible : Visibility.Collapsed;
        Hint.Text = group ? "选择成员后为其选模，再用 @ 点名发送。" : "";
        displayed.Clear();
        if (CurrentSession is { } session)
        {
            foreach (var entry in session.Messages(CurrentLane))
                displayed.Add(entry);
        }
        ScrollLatest();
        UpdateControls();
    }

    private void RestoreLaneSelection()
    {
        var selection = CurrentSession?.Selections.GetValueOrDefault(CurrentLane);
        loadingSelection = true;
        try
        {
            Agent.SelectedItem = CurrentLane == Lane.Group ? groupEditor :
                selection?.Member ?? (CurrentLane == Lane.Review ? Member.DeepSeek : Member.Codex);
            RefreshModels(SavedModel());
        }
        finally { loadingSelection = false; }
    }

    private void ScrollLatest()
    {
        if (displayed.Count > 0)
            Transcript.ScrollIntoView(displayed[^1]);
    }

    private void UpdateControls()
    {
        bool idle = run is null;
        Projects.IsEnabled = Sessions.IsEnabled = Lanes.IsEnabled = Open.IsEnabled = idle;
        Send.IsEnabled = Team.IsEnabled = idle && CurrentSession is { Archived: false };
        Stop.IsEnabled = !idle && !run!.IsCancellationRequested;
        Agent.IsEnabled = Model.IsEnabled = TestConnection.IsEnabled = ReloadModels.IsEnabled = idle;
        OpenCodexHistory.IsEnabled = idle && CurrentProject is not null;
        EmptyTranscript.Visibility = displayed.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyTranscript.Text = CurrentSession is null ? "打开项目目录或选择会话开始。" : CurrentLane switch
        {
            Lane.Review => "在这里请另一位成员复核主聊的结果。",
            Lane.Group => "在消息中用 @ 点名成员，一起讨论。",
            _ => "选择成员，在下方输入任务。"
        };
        UpdateMessageActions();
    }

    private void Persist()
    {
        if (CurrentProject is { } project && CurrentSession is { } session)
            project.ActiveSession = project.Sessions.IndexOf(session);
        store.Save(workspace);
    }

    private void OpenProject(object sender, RoutedEventArgs e)
    {
        if (run is not null)
            return;
        var dialog = new OpenFolderDialog { Title = "选择项目目录" };
        if (dialog.ShowDialog(this) != true)
            return;
        Apply(() =>
        {
            workspace.Open(dialog.FolderName);
            ResetDraft();
            Archived.IsChecked = false;
            RefreshProjects();
            Persist();
            Status.Text = "项目已打开。";
            _ = RefreshCodexHistoryStatusAsync();
        });
    }

    private void ProjectChanged(object sender, SelectionChangedEventArgs e)
    {
        if (refreshing || Projects.SelectedIndex < 0)
            return;
        workspace.ActiveProject = Projects.SelectedIndex;
        ResetDraft();
        RefreshSessions();
        Apply(Persist);
        _ = RefreshCodexHistoryStatusAsync();
    }

    private void SessionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (refreshing)
            return;
        ResetDraft();
        ShowConversation();
        Apply(Persist);
    }

    private void LaneChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ReferenceEquals(e.Source, Lanes))
            ShowConversation();
    }

    private void AgentChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Model is null)
            return;
        bool restoring = loadingSelection;
        loadingSelection = true;
        try
        {
            if (CurrentLane == Lane.Group && Agent.SelectedItem is Member selected)
                groupEditor = selected;
            RefreshModels(restoring ? "" : CurrentLane == Lane.Group ? SavedModel() : "");
        }
        finally { loadingSelection = restoring; }
        if (CodexWrite is not null)
            CodexWrite.Visibility = CurrentLane == Lane.Main && CurrentMember == Member.Codex ? Visibility.Visible : Visibility.Collapsed;
        SaveLaneSelection();
        if (IsLoaded && !restoring && !catalogs.ContainsKey(CurrentMember) && !catalogErrors.ContainsKey(CurrentMember))
            _ = RefreshCatalogAsync(CurrentMember);
    }

    private string SavedModel()
    {
        var session = CurrentSession;
        return CurrentLane == Lane.Group ? session?.GroupModels.GetValueOrDefault(CurrentMember) ?? "" :
            session?.Selections.GetValueOrDefault(CurrentLane)?.Model ?? "";
    }

    private void RefreshModels(string selected)
    {
        var member = CurrentMember;
        ModelOption[] models = catalogs.TryGetValue(member, out var catalog) ? catalog :
            AgentGateway.Models(workspace, member).Append(selected).Where(id => id.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).Select(id => new ModelOption(id, id)).ToArray();
        var service = new ModelOption("", "服务默认模型");
        Model.ItemsSource = models.Prepend(service).ToArray();
        Model.SelectedItem = models.FirstOrDefault(item => item.CanSelect && item.Id == selected) ?? service;
        RefreshCatalogStatus();
    }

    private void ModelChanged(object sender, SelectionChangedEventArgs e) => SaveLaneSelection();

    private void SaveLaneSelection()
    {
        if (loadingSelection || Sessions is null || Lanes is null || Status is null ||
            CurrentSession is not { } session)
            return;
        if (CurrentLane == Lane.Group)
            session.GroupModels[CurrentMember] = CurrentModel;
        else
            session.Selections[CurrentLane] = new(CurrentMember, CurrentModel);
        Apply(Persist);
    }

    private void RefreshCatalogStatus()
    {
        if (ModelStatus is null)
            return;
        Member member = CurrentMember;
        string status;
        if (catalogRequests.ContainsKey(member))
            status = $"{member} · 正在读取模型";
        else if (catalogErrors.TryGetValue(member, out var failure))
            status = catalogs.ContainsKey(member) ? $"上次读取的模型 · {failure}" : failure;
        else if (catalogs.TryGetValue(member, out var models))
        {
            int available = models.Count(item => item.CanSelect);
            status = $"{member} · {available} 个可选";
            if (available < models.Length)
                status += $" · {models.Length - available} 个锁定";
        }
        else
            status = $"{member} · 模型待刷新";
        ModelStatus.Text = status;
        ModelStatus.ToolTip = status;
    }

    private async void ReloadModelsClick(object sender, RoutedEventArgs e) =>
        await RefreshCatalogAsync(CurrentMember, force: true);

    private async Task RefreshCatalogAsync(Member member, bool force = false)
    {
        if (!force && catalogRequests.ContainsKey(member))
            return;
        int requestId = ++catalogRequestId;
        catalogRequests[member] = requestId;
        RefreshCatalogStatus();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            string directory = WorkspaceStore.DataDirectory;
            Directory.CreateDirectory(directory);
            var models = await gateway.ModelCatalogAsync(member, directory, timeout.Token);
            if (catalogRequests.GetValueOrDefault(member) == requestId)
            {
                catalogs[member] = models;
                catalogErrors.Remove(member);
            }
        }
        catch (Exception error)
        {
            if (catalogRequests.GetValueOrDefault(member) == requestId)
                catalogErrors[member] = error is OperationCanceledException ? $"{member} 模型读取超时。" :
                    error.Message.Split('\n')[0].Trim();
        }
        finally
        {
            if (catalogRequests.GetValueOrDefault(member) == requestId)
            {
                catalogRequests.Remove(member);
                if (CurrentMember == member)
                {
                    if (run is null && !Model.IsDropDownOpen)
                        ApplyCatalogToPicker();
                    else
                        RefreshCatalogStatus();
                }
            }
        }
    }

    private void ModelDropDownClosed(object sender, EventArgs e) => ApplyCatalogToPicker();

    private void ApplyCatalogToPicker()
    {
        if (run is not null)
            return;
        loadingSelection = true;
        try { RefreshModels(CurrentSession is null ? CurrentModel : SavedModel()); }
        finally { loadingSelection = false; }
    }

    private void MainContextChanged(object sender, RoutedEventArgs e)
    {
        if (ReviewContextPanel is null)
            return;
        bool show = CurrentLane == Lane.Review && MainContext.IsChecked == true && CurrentSession is not null;
        ReviewContextPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show)
        {
            var entries = CurrentSession!.Messages(Lane.Main).Where(item => !item.Error).TakeLast(6);
            string text = string.Join("\n\n", entries.Select(item => item.Author + "\n" +
                (item.Text.Length <= 3000 ? item.Text : item.Text[..3000] + "…")));
            ReviewContextText.Text = text.Length > 0 ? text : "主聊暂无消息。";
        }
    }

    private async Task RefreshCodexHistoryStatusAsync()
    {
        historyScan?.Cancel();
        if (CurrentProject is not { } project)
        {
            CodexHistoryStatus.Text = "";
            CodexHistoryStatus.ToolTip = null;
            return;
        }

        using var scan = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        historyScan = scan;
        CodexHistoryStatus.Text = "正在查找 Codex 会话…";
        CodexHistoryStatus.ToolTip = null;
        try
        {
            var page = await gateway.ListCodexHistoryAsync(CodexHistory.Roots(project), false, null, "", scan.Token);
            if (ReferenceEquals(historyScan, scan) && !scan.IsCancellationRequested)
            {
                string extra = page.Cursor is null ? "" : "+";
                CodexHistoryStatus.Text = page.Chats.Length == 0
                    ? "可查看归档或关联旧目录"
                    : $"找到 {page.Chats.Length}{extra} 条未归档会话";
            }
        }
        catch (Exception error)
        {
            if (ReferenceEquals(historyScan, scan) && IsLoaded)
            {
                CodexHistoryStatus.Text = "暂未读取到历史";
                CodexHistoryStatus.ToolTip = error.Message;
            }
        }
        finally
        {
            if (ReferenceEquals(historyScan, scan))
                historyScan = null;
        }
    }

    private void CodexHistoryClick(object sender, RoutedEventArgs e)
    {
        if (run is not null || CurrentProject is not { } project)
            return;
        var window = new CodexHistoryWindow(this, project, gateway, paths =>
        {
            var previous = project.CodexHistoryPaths;
            project.CodexHistoryPaths = paths.ToList();
            try { store.Save(workspace); }
            catch (Exception error)
            {
                project.CodexHistoryPaths = previous;
                MessageBox.Show(this, error.Message, "无法保存历史目录");
                return false;
            }
            _ = RefreshCodexHistoryStatusAsync();
            return true;
        });
        if (window.ShowDialog() != true || window.Imported is not { } imported)
            return;

        Apply(() =>
        {
            var previous = project.ActiveSession;
            project.Sessions.Add(imported);
            project.ActiveSession = project.Sessions.Count - 1;
            try { store.Save(workspace); }
            catch
            {
                project.Sessions.RemoveAt(project.Sessions.Count - 1);
                project.ActiveSession = previous;
                throw;
            }
            ResetDraft();
            Archived.IsChecked = false;
            Lanes.SelectedIndex = (int)Lane.Main;
            RefreshSessions(imported);
            Status.Text = $"已导入 {imported.Messages(Lane.Main).Count} 条 Codex 历史消息。";
        });
    }

    private void NewSession(object sender, RoutedEventArgs e)
    {
        if (run is not null || CurrentProject is not { } project)
            return;
        var title = Dialogs.Text(this, "新建会话", "会话名称", $"会话 {project.Sessions.Count + 1}");
        if (title is not null)
            AddSession(project, new ChatSession { Title = title });
    }

    private void AddSession(Project project, ChatSession session) => Apply(() =>
    {
        project.Sessions.Add(session);
        Archived.IsChecked = false;
        RefreshSessions(session);
        Persist();
    });

    private void RenameSession(object sender, RoutedEventArgs e)
    {
        if (run is not null || CurrentSession is not { } session)
            return;
        var title = Dialogs.Text(this, "重命名会话", "会话名称", session.Title);
        if (title is null)
            return;
        session.Title = title;
        RefreshSessions(session);
        Apply(Persist);
    }

    private void ArchiveSession(object sender, RoutedEventArgs e)
    {
        if (run is not null || CurrentSession is not { } session)
            return;
        session.Archived = !session.Archived;
        RefreshSessions();
        Apply(Persist);
    }

    private void ToggleArchived(object sender, RoutedEventArgs e)
    {
        if (run is not null)
        {
            Archived.IsChecked = CurrentSession?.Archived == true;
            return;
        }
        RefreshSessions();
    }

    private void TranscriptSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateMessageActions();

    private void UpdateMessageActions()
    {
        if (ReviewSelection is null || BranchSelection is null || Transcript is null)
            return;
        bool selected = run is null && Transcript.SelectedItem is ChatEntry;
        BranchSelection.IsEnabled = selected;
        ReviewSelection.Visibility = CurrentLane == Lane.Main ? Visibility.Visible : Visibility.Collapsed;
        ReviewSelection.IsEnabled = selected && CurrentSession is { Archived: false };
    }

    private void ReviewSelectionClick(object sender, RoutedEventArgs e)
    {
        if (run is not null || CurrentSession is not { Archived: false } || CurrentLane != Lane.Main ||
            Transcript.SelectedItem is not ChatEntry entry)
            return;
        string excerpt = entry.Text.Length <= 12000 ? entry.Text : entry.Text[..12000] + "\n[引用已截断]";
        const string request = "请复核以下内容，指出需要修改的地方并说明依据。";
        Lanes.SelectedIndex = (int)Lane.Review;
        Composer.Text = request + "\n\n" + excerpt;
        Composer.Focus();
        Composer.Select(0, request.Length);
        Status.Text = "已把所选消息放入辅助讨论草稿。";
    }

    private void BranchClick(object sender, RoutedEventArgs e)
    {
        if (run is not null || CurrentProject is not { } project || CurrentSession is not { } session)
            return;
        if (Transcript.SelectedIndex < 0)
        {
            Status.Text = "先点击一条消息的标题，再创建分支。";
            return;
        }
        AddSession(project, session.Branch(CurrentLane, Transcript.SelectedIndex));
    }

    private void AttachClick(object sender, RoutedEventArgs e)
    {
        var selection = new OpenFileDialog { Multiselect = true, Title = "添加文本附件" };
        if (selection.ShowDialog(this) == true)
        {
            attachments.AddRange(selection.FileNames.Except(attachments, StringComparer.OrdinalIgnoreCase));
            ShowAttachments();
        }
    }

    private void ClearAttachments(object sender, RoutedEventArgs e)
    {
        attachments.Clear();
        ShowAttachments();
    }

    private void ResetDraft()
    {
        attachments.Clear();
        Composer.Clear();
        ShowAttachments();
    }

    private void ShowAttachments()
    {
        var selected = workspace.Skills.Where(skill => activeSkills.Contains(skill.Path)).Select(skill => "Skill · " + skill.Name);
        Attachments.Text = string.Join("　", attachments.Select(Path.GetFileName).Concat(selected));
    }

    private void SettingsClick(object sender, RoutedEventArgs e)
    {
        if (run is not null)
            return;
        Apply(() =>
        {
            if (Dialogs.Settings(this, workspace))
            {
                catalogs.Clear();
                catalogErrors.Clear();
                ApplyCatalogToPicker();
                Persist();
                Status.Text = "成员设置已保存。";
                _ = Task.WhenAll(Members.Select(member => RefreshCatalogAsync(member, force: true))
                    .Append(RefreshCodexHistoryStatusAsync()));
            }
        });
    }

    private void SkillsClick(object sender, RoutedEventArgs e)
    {
        if (run is not null)
            return;
        Apply(() =>
        {
            Dialogs.Skills(this, workspace.Skills, activeSkills);
            ShowAttachments();
            Persist();
        });
    }

    private async void TestConnectionClick(object sender, RoutedEventArgs e)
    {
        if (run is not null)
            return;
        Member member = CurrentMember;
        string model = CurrentModel;
        await RunAsync(async token =>
        {
            Status.Text = $"正在测试 {member}…";
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(75));
            try
            {
                var reply = await gateway.ProbeAsync(member, model, deadline.Token);
                Status.Text = $"{member} 连接成功，已收到测试回复。";
                Dialogs.Report(this, $"{member} 连接测试", FormatReply(reply));
            }
            catch (Exception) when (deadline.IsCancellationRequested && !token.IsCancellationRequested)
            {
                Status.Text = $"{member} 连接测试超时。请确认登录、网络和模型。";
            }
        });
    }

    private async void QuotaClick(object sender, RoutedEventArgs e)
    {
        if (run is not null)
            return;
        string directory = CurrentProject is { } project && Directory.Exists(project.Directory)
            ? project.Directory : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        await RunAsync(async token =>
        {
            Status.Text = "正在查询服务商额度…";
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            async Task<string> Read(string label, Func<Task<string>> request)
            {
                try { return await request(); }
                catch (Exception error) { return label + " · 查询失败 · " + error.Message; }
            }
            var results = await Task.WhenAll(
                Read("Codex", () => gateway.CodexQuotaAsync(directory, deadline.Token)),
                Read("DeepSeek", () => gateway.BalanceAsync(deadline.Token)));
            token.ThrowIfCancellationRequested();
            Dialogs.Report(this, "额度与余额", string.Join("\n\n", results) +
                "\n\nAntigravity · 在已登录的 CLI 内运行 /usage 查看额度。");
        });
    }

    private void ComposerKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.Control)
            return;
        e.Handled = true;
        if (Send.IsEnabled)
            SendClick(sender, e);
    }

    private async void SendClick(object sender, RoutedEventArgs e)
    {
        if (run is not null || CurrentProject is not { } project || CurrentSession is not { Archived: false } session)
            return;
        string question = Composer.Text.Trim();
        if (question.Length == 0)
            return;

        var lane = CurrentLane;
        var member = CurrentMember;
        string model = CurrentModel;
        var recipients = lane == Lane.Group ? PromptContext.Recipients(question) : [member];
        if (recipients.Length == 0)
        {
            Status.Text = "请使用 @ 点名至少一位成员。";
            return;
        }
        bool write = lane == Lane.Main && member == Member.Codex && CodexWrite.IsChecked == true;
        await RunAsync(async token =>
        {
            string materials = ReadMaterials();
            var history = PromptContext.Transcript(session.Messages(lane));
            var main = lane == Lane.Review && MainContext.IsChecked == true
                ? PromptContext.Transcript(session.Messages(Lane.Main)) : "";
            string prompt = PromptContext.Build(question, materials, history, main);
            string files = materials.Length > 0 ? "\n\n[已附加文本附件或技能说明]" : "";
            AddMessage(session, lane, "你", question + files, materials: materials);
            Persist();
            Composer.Clear();
            ClearAttachments(this, e);
            Status.Text = "等待 " + string.Join("、", recipients);
            var outcomes = await Task.WhenAll(recipients.Select(async recipient =>
            {
                try
                {
                    string chosen = lane == Lane.Group ? session.GroupModels.GetValueOrDefault(recipient) ?? "" : model;
                    if (chosen.Length > 0 && catalogs.TryGetValue(recipient, out var catalog) &&
                        !catalog.Any(item => item.CanSelect && item.Id == chosen))
                        throw new InvalidOperationException($"已选模型 {chosen} 不在 {recipient} 的可用列表中。请重新选择。");
                    var answer = await gateway.AskAsync(recipient, chosen, project.Directory,
                        prompt, write, text => UpdatePending(recipient, text), token);
                    RemovePending(recipient);
                    string author = chosen.Length == 0 ? recipient.ToString() : $"{recipient} · {chosen}";
                    AddMessage(session, lane, author, FormatReply(answer));
                    Persist();
                    return true;
                }
                catch (Exception error) when (!token.IsCancellationRequested)
                {
                    string partial = pending.TryGetValue(recipient, out var entry) ? "\n\n已收到的部分内容\n" + entry.Text : "";
                    RemovePending(recipient);
                    AddMessage(session, lane, recipient.ToString(), error.Message + partial, true);
                    Persist();
                    return false;
                }
            }));
            Status.Text = outcomes.All(success => success) ? $"已收到 {outcomes.Length} 条回复。" : "部分回复失败。详情见对话记录。";
        },
        () =>
        {
            foreach (var (author, entry) in pending.ToArray())
            {
                RemovePending(author);
                AddMessage(session, lane, author.ToString(), entry.Text + "\n\n[任务已停止]", true);
            }
            Persist();
        });
    }

    private async void TeamClick(object sender, RoutedEventArgs e)
    {
        if (run is not null || CurrentProject is not { } project || CurrentSession is not { Archived: false } session)
            return;
        TeamJob? job = null;
        Apply(() =>
        {
            var roster = Members.Where(gateway.IsConfigured).ToDictionary(item => item,
                item => catalogs.TryGetValue(item, out var models)
                    ? models.Where(model => model.CanSelect).Select(model => model.Id).ToArray()
                    : AgentGateway.Models(workspace, item));
            if (roster.Count == 0)
                throw new InvalidOperationException("请先在成员设置中配置至少一个成员。");
            if (Dialogs.Team(this, roster.Keys.ToArray()) is { } draft)
            {
                draft.Roster = roster;
                draft.Materials = ReadMaterials();
                job = draft;
            }
        });
        if (job is null)
            return;

        session.Jobs.Add(job);
        Lanes.SelectedIndex = (int)Lane.Main;
        AddMessage(session, Lane.Main, "你 · 项目小队", job.Goal);
        ClearAttachments(this, e);
        await ExecuteTeam(project, session, job);
    }

    private async void JobsClick(object sender, RoutedEventArgs e)
    {
        if (run is not null || CurrentProject is not { } project || CurrentSession is not { } session)
            return;
        if (Dialogs.Jobs(this, session.Jobs, session.Archived) is not { } job)
            return;
        Lanes.SelectedIndex = (int)Lane.Main;
        await ExecuteTeam(project, session, job);
    }

    private Task ExecuteTeam(Project project, ChatSession session, TeamJob job) => RunAsync(async token =>
    {
        try
        {
            await teamRunner.RunAsync(job, project.Directory, stage => Status.Text = stage,
                text => UpdatePending(job.Planner, text),
                (member, heading, answer) =>
                {
                    RemovePending(job.Planner);
                    AddMessage(session, Lane.Main, $"{member} · {heading}", FormatReply(answer));
                }, Persist, token);
            Status.Text = "小队已完成。";
        }
        catch (Exception error)
        {
            job.State = token.IsCancellationRequested ? "已停止" : "失败";
            if (!token.IsCancellationRequested)
                AddMessage(session, Lane.Main, "项目小队", error.Message, true);
            Persist();
            throw;
        }
    });

    private string ReadMaterials() => PromptContext.Materials(
        attachments.Concat(workspace.Skills.Where(skill => activeSkills.Contains(skill.Path)).Select(skill => skill.Path)));

    private void AddMessage(ChatSession session, Lane lane, string author, string text, bool error = false, string materials = "")
    {
        var entry = new ChatEntry(error ? author + " · 错误" : author, text, DateTimeOffset.Now, error, materials);
        session.Messages(lane).Add(entry);
        if (session == CurrentSession && lane == CurrentLane)
        {
            displayed.Insert(displayed.Count - pending.Count, entry);
            EmptyTranscript.Visibility = Visibility.Collapsed;
            ScrollLatest();
        }
    }

    private void UpdatePending(Member member, string text)
    {
        var next = new ChatEntry(member + " · 正在生成", text, DateTimeOffset.Now);
        if (pending.TryGetValue(member, out var previous))
            displayed[displayed.IndexOf(previous)] = next;
        else
            displayed.Add(next);
        pending[member] = next;
        ScrollLatest();
    }

    private void RemovePending(Member member)
    {
        if (pending.Remove(member, out var entry))
            displayed.Remove(entry);
    }

    private static string FormatReply(AgentReply reply) => reply.Text +
        (reply.Tokens is int tokens ? $"\n\n用量 · {tokens:N0} tokens" : "") +
        (reply.Notice.Length > 0 ? "\n\n" + reply.Notice : "");

    private async Task RunAsync(Func<CancellationToken, Task> operation, Action? onCancel = null)
    {
        using var cancellation = new CancellationTokenSource();
        run = cancellation;
        UpdateControls();
        try
        {
            await operation(cancellation.Token);
        }
        catch (Exception) when (cancellation.IsCancellationRequested)
        {
            if (onCancel is not null)
                Apply(onCancel);
            Status.Text = "已停止。";
        }
        catch (Exception error)
        {
            Status.Text = error.Message;
            Status.ToolTip = error.Message;
        }
        finally
        {
            foreach (var key in pending.Keys.ToArray())
                RemovePending(key);
            run = null;
            UpdateControls();
        }
    }

    private void StopClick(object sender, RoutedEventArgs e)
    {
        run?.Cancel();
        UpdateControls();
    }

    private void Apply(Action action)
    {
        try { action(); }
        catch (Exception error)
        {
            Status.Text = error.Message;
            Status.ToolTip = error.Message;
        }
    }
}

