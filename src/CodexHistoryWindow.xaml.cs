using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Synapse.Windows;

public partial class CodexHistoryWindow : Window
{
    private readonly Project project;
    private readonly AgentGateway gateway;
    private readonly Func<string[], bool> savePaths;
    private readonly ObservableCollection<CodexThread> threads = [];
    private readonly ObservableCollection<CodexHistoryMessage> messages = [];
    private readonly HashSet<string> threadIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> messageIds = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource closing = new();
    private string? threadCursor;
    private string? messageCursor;
    private string searchText = "";
    private bool searchArchived;
    private bool turnPaging;
    private bool busy;
    private bool finished;
    private bool replacingThreads;

    internal ChatSession? Imported { get; private set; }

    internal CodexHistoryWindow(Window owner, Project project, AgentGateway gateway, Func<string[], bool> savePaths)
    {
        Owner = owner;
        this.project = project;
        this.gateway = gateway;
        this.savePaths = savePaths;
        InitializeComponent();
        Threads.ItemsSource = threads;
        Messages.ItemsSource = messages;
        ShowPaths();
        UpdateButtons();
        Loaded += async (_, _) => await LoadThreadsAsync(reset: true);
        Closed += (_, _) =>
        {
            finished = true;
            closing.Cancel();
            closing.Dispose();
        };
    }

    private void ShowPaths()
    {
        Paths.Text = string.Join("  ·  ", CodexHistory.Roots(project));
    }

    private async void SearchClick(object sender, RoutedEventArgs e) => await LoadThreadsAsync(reset: true);
    private async void MoreThreadsClick(object sender, RoutedEventArgs e) => await LoadThreadsAsync(reset: false);
    private async void MoreMessagesClick(object sender, RoutedEventArgs e) => await LoadMessagesAsync(reset: false);

    private async void QueryKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        e.Handled = true;
        await LoadThreadsAsync(reset: true);
    }

    private async void PathsClick(object sender, RoutedEventArgs e)
    {
        if (busy || Dialogs.CodexPaths(this, project) is not { } paths || !savePaths(paths))
            return;
        ShowPaths();
        await LoadThreadsAsync(reset: true);
    }

    private async Task LoadThreadsAsync(bool reset)
    {
        if (busy || finished)
            return;

        if (reset)
        {
            searchText = Query.Text.Trim();
            searchArchived = Archived.IsChecked == true;
            replacingThreads = true;
            threads.Clear();
            threadIds.Clear();
            threadCursor = null;
            ClearMessages();
            replacingThreads = false;
        }
        else if (threadCursor is null)
            return;

        await FetchAsync("正在读取 Codex 项目会话…", async token =>
        {
            var page = await gateway.ListCodexHistoryAsync(CodexHistory.Roots(project), searchArchived, threadCursor, searchText, token);
            token.ThrowIfCancellationRequested();
            threadCursor = page.Cursor != threadCursor ? page.Cursor : null;
            foreach (var thread in page.Chats.Where(thread => threadIds.Add(thread.Id)))
                threads.Add(thread);
            Status.Text = threads.Count == 0
                ? (searchText.Length == 0 ? "当前目录未找到匹配会话。可检查归档，或关联旧项目目录。" : "没有匹配该标题的会话。")
                : $"已读取 {threads.Count} 条会话。选择一条预览消息。";
        });
    }

    private async void ThreadChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!replacingThreads && !busy && Threads.SelectedItem is CodexThread)
            await LoadMessagesAsync(reset: true);
    }

    private void ClearMessages()
    {
        messages.Clear();
        messageIds.Clear();
        messageCursor = null;
        turnPaging = false;
        Preview.Clear();
        Source.Text = "";
        AllLoaded.IsChecked = false;
    }

    private async Task LoadMessagesAsync(bool reset)
    {
        if (busy || finished || Threads.SelectedItem is not CodexThread thread)
            return;
        if (reset)
        {
            ClearMessages();
            Source.Text = thread.Directory;
        }
        else if (messageCursor is null)
            return;

        await FetchAsync("正在读取 Codex 聊天正文…", async token =>
        {
            // Some pages contain only tool events. Keep the action bounded and retain its next cursor.
            for (int attempt = 0; attempt < 3; attempt++)
            {
                var page = await gateway.ReadCodexHistoryAsync(thread, messageCursor, turnPaging, token);
                token.ThrowIfCancellationRequested();
                messageCursor = page.Cursor != messageCursor ? page.Cursor : null;
                turnPaging = page.TurnPaging;
                int previousCount = messages.Count;
                foreach (var message in page.Messages.Where(message => messageIds.Add(message.Id)))
                    messages.Add(message);
                if (messages.Count > previousCount || messageCursor is null)
                    break;
            }

            if (Messages.SelectedItem is null && messages.Count > 0)
                Messages.SelectedIndex = 0;
            Status.Text = messages.Count > 0 ? $"已加载 {messages.Count} 条文字消息。":
                messageCursor is null ? "这条会话没有可导入的文字消息。" : "本页为工具记录，可继续加载更早消息。";
        });
    }

    private async Task FetchAsync(string status, Func<CancellationToken, Task> action)
    {
        busy = true;
        Status.Text = status;
        UpdateButtons();
        try
        {
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(closing.Token);
            timer.CancelAfter(TimeSpan.FromSeconds(45));
            await action(timer.Token);
        }
        catch (Exception error) when (!finished)
        {
            Status.Text = error is OperationCanceledException ? "历史读取超时，请重新查找或选择会话。" : error.Message;
        }
        catch (Exception) when (finished) { }
        finally
        {
            busy = false;
            if (!finished)
                UpdateButtons();
        }
    }

    private void MessageChanged(object sender, SelectionChangedEventArgs e)
    {
        Preview.Text = (Messages.SelectedItem as CodexHistoryMessage)?.Text ?? "";
        Preview.CaretIndex = 0;
        Preview.ScrollToHome();
        UpdateButtons();
    }

    private void PreviewSelectionChanged(object sender, RoutedEventArgs e) => UpdateButtons();

    private void MessageCheck(object sender, RoutedEventArgs e) => UpdateButtons();

    private void AllLoadedClick(object sender, RoutedEventArgs e)
    {
        bool include = AllLoaded.IsChecked == true;
        foreach (var message in messages)
            message.Included = include;
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        if (ImportMessages is null)
            return;
        Threads.IsEnabled = Messages.IsEnabled = Query.IsEnabled = Archived.IsEnabled = Search.IsEnabled = EditPaths.IsEnabled = !busy;
        MoreThreads.IsEnabled = !busy && threadCursor is not null;
        MoreMessages.IsEnabled = !busy && messageCursor is not null;
        AllLoaded.IsEnabled = !busy && messages.Count > 0;
        int selected = messages.Count(message => message.Included);
        AllLoaded.IsChecked = messages.Count > 0 && selected == messages.Count;
        ImportMessages.IsEnabled = !busy && selected > 0;
        ImportMessages.Content = selected == 0 ? "导入为新会话" : $"导入 {selected} 条为新会话";
        ImportExcerpt.IsEnabled = !busy && Messages.SelectedItem is CodexHistoryMessage &&
            !string.IsNullOrWhiteSpace(Preview.SelectedText);
    }

    private void ImportClick(object sender, RoutedEventArgs e)
    {
        if (!busy && Threads.SelectedItem is CodexThread thread)
        {
            var selected = messages.Where(message => message.Included).Reverse().ToArray();
            if (selected.Length == 0)
                return;
            Imported = CodexHistory.Import(thread, selected);
            DialogResult = true;
        }
    }

    private void ImportExcerptClick(object sender, RoutedEventArgs e)
    {
        if (!busy && Threads.SelectedItem is CodexThread thread && Messages.SelectedItem is CodexHistoryMessage message &&
            !string.IsNullOrWhiteSpace(Preview.SelectedText))
        {
            Imported = CodexHistory.Import(thread, [message], Preview.SelectedText);
            DialogResult = true;
        }
    }
}
