using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace Synapse.Windows;

internal static class Dialogs
{
    private static (Window Window, StackPanel Content, StackPanel Actions) Create(Window owner, string title,
        double width = 560, double height = 420)
    {
        var dialog = new Window
        {
            Owner = owner, Title = title, Width = width, Height = height, MinWidth = 350, MinHeight = 200,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false
        };
        var frame = new DockPanel { Margin = new Thickness(17) };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
        DockPanel.SetDock(actions, Dock.Bottom);
        frame.Children.Add(actions);
        var content = new StackPanel();
        frame.Children.Add(new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        dialog.Content = frame;
        return (dialog, content, actions);
    }

    private static Button Button(Panel parent, string text, Action action, bool primary = false)
    {
        var button = new Button { Content = text, IsDefault = primary };
        if (primary)
            button.SetResourceReference(FrameworkElement.StyleProperty, "Primary");
        button.Click += (_, _) => action();
        parent.Children.Add(button);
        return button;
    }

    private static void Cancel(Window dialog, Panel buttons, string label = "取消")
    {
        var button = Button(buttons, label, dialog.Close);
        button.IsCancel = true;
    }

    private static TextBlock Label(Panel parent, string text, bool emphasized = false)
    {
        var label = new TextBlock
        {
            Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 4),
            FontWeight = emphasized ? FontWeights.SemiBold : FontWeights.Normal
        };
        parent.Children.Add(label);
        return label;
    }

    private static TextBox Box(Panel parent, string value = "", bool multi = false)
    {
        var box = new TextBox
        {
            Text = value, AcceptsReturn = multi, TextWrapping = multi ? TextWrapping.Wrap : TextWrapping.NoWrap,
            VerticalScrollBarVisibility = multi ? ScrollBarVisibility.Auto : ScrollBarVisibility.Hidden
        };
        if (multi)
            box.Height = 90;
        parent.Children.Add(box);
        return box;
    }

    public static string? Text(Window owner, string title, string label, string value)
    {
        var (dialog, panel, buttons) = Create(owner, title, 430, 200);
        Label(panel, label);
        var text = Box(panel, value);
        dialog.Loaded += (_, _) => { text.Focus(); text.SelectAll(); };
        Cancel(dialog, buttons);
        Button(buttons, "保存", () =>
        {
            if (!string.IsNullOrWhiteSpace(text.Text))
                dialog.DialogResult = true;
        }, true);
        return dialog.ShowDialog() == true ? text.Text.Trim() : null;
    }

    public static string[]? CodexPaths(Window owner, Project project)
    {
        var (dialog, panel, buttons) = Create(owner, "关联 Codex 历史目录", 620, 345);
        Label(panel, "当前项目目录", true);
        Label(panel, project.Directory);
        Label(panel, "每行填写一个旧工作目录的完整路径。已移动或不存在的旧目录仍可用于匹配历史。");
        var input = Box(panel, string.Join(Environment.NewLine, project.CodexHistoryPaths), multi: true);
        var error = Label(panel, "");
        string[]? paths = null;
        Cancel(dialog, buttons);
        Button(buttons, "保存", () =>
        {
            try
            {
                string current = CodexHistory.NormalizeDirectory(project.Directory);
                paths = input.Text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                    .Select(CodexHistory.NormalizeDirectory).Where(path => !path.Equals(current, StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                dialog.DialogResult = true;
            }
            catch (Exception problem) when (problem is ArgumentException or InvalidDataException or NotSupportedException)
            {
                error.Text = problem.Message;
            }
        }, true);
        return dialog.ShowDialog() == true ? paths : null;
    }

    public static bool Settings(Window owner, Workspace workspace)
    {
        var (dialog, panel, buttons) = Create(owner, "成员设置", 650, 650);
        var executables = new Dictionary<Member, TextBox>();
        var models = new Dictionary<Member, TextBox>();
        foreach (var member in Enum.GetValues<Member>())
        {
            Label(panel, member.ToString(), true);
            var item = workspace.Members[member];
            if (member != Member.DeepSeek)
            {
                Label(panel, $"{(member == Member.Codex ? "codex.exe" : "agy.exe")} 完整路径（填空时自动查找）");
                var row = new DockPanel();
                panel.Children.Add(row);
                var browse = Button(row, "浏览…", () =>
                {
                    var file = new OpenFileDialog { Filter = "可执行文件 (*.exe)|*.exe" };
                    if (file.ShowDialog(dialog) == true)
                        executables[member].Text = file.FileName;
                });
                DockPanel.SetDock(browse, Dock.Right);
                executables[member] = Box(row, item.Executable);
                Label(panel, $"当前检测：{AgentGateway.Locate(workspace, member) ?? "未找到，请先安装对应 CLI"}");
            }

            Label(panel, "可选模型 ID（用逗号分隔）");
            models[member] = Box(panel, item.Models);
        }

        Label(panel, "DeepSeek API 密钥");
        var secret = new PasswordBox { Margin = new Thickness(0, 0, 0, 3) };
        panel.Children.Add(secret);
        var clear = new CheckBox { Content = "清除已保存的密钥", Margin = new Thickness(0, 4, 0, 0) };
        panel.Children.Add(clear);
        Label(panel, "留空时沿用已保存的密钥。输入的新密钥按当前 Windows 用户加密保存。");
        Cancel(dialog, buttons);
        Button(buttons, "保存", () =>
        {
            try
            {
                if (clear.IsChecked == true || secret.Password.Length > 0)
                    LocalSecrets.Write(clear.IsChecked == true ? "" : secret.Password);
                foreach (var member in Enum.GetValues<Member>())
                    workspace.Members[member] = new(executables.GetValueOrDefault(member)?.Text.Trim() ?? "", models[member].Text.Trim());
                dialog.DialogResult = true;
            }
            catch (Exception error) { MessageBox.Show(dialog, error.Message, "保存失败"); }
        }, true);
        return dialog.ShowDialog() == true;
    }

    public static void Skills(Window owner, List<Skill> library, HashSet<string> active)
    {
        var (dialog, panel, buttons) = Create(owner, "技能库");
        Label(panel, "选中的 SKILL.md 会随消息或小队任务一起发送。");
        var rows = new StackPanel();
        panel.Children.Add(rows);
        void Refresh()
        {
            rows.Children.Clear();
            foreach (var skill in library)
            {
                var row = new CheckBox { Content = skill.Name, ToolTip = skill.Path,
                    IsChecked = active.Contains(skill.Path), Margin = new Thickness(0, 4, 0, 4) };
                row.Checked += (_, _) => active.Add(skill.Path);
                row.Unchecked += (_, _) => active.Remove(skill.Path);
                rows.Children.Add(row);
            }
        }
        Refresh();

        Button(buttons, "导入 SKILL.md", () =>
        {
            var file = new OpenFileDialog { Filter = "SKILL.md|SKILL.md", Title = "选择技能文件" };
            if (file.ShowDialog(dialog) != true)
                return;
            if (library.All(item => !item.Path.Equals(file.FileName, StringComparison.OrdinalIgnoreCase)))
                library.Add(new Skill(Directory.GetParent(file.FileName)?.Name ?? "SKILL.md", file.FileName));
            active.Add(file.FileName);
            Refresh();
        });
        Cancel(dialog, buttons, "完成");
        dialog.ShowDialog();
    }

    public static void Report(Window owner, string title, string body)
    {
        var (dialog, panel, buttons) = Create(owner, title, 670, 390);
        var text = Box(panel, body, true);
        text.IsReadOnly = true;
        text.Height = 255;
        Cancel(dialog, buttons, "关闭");
        dialog.ShowDialog();
    }

    public static TeamJob? Team(Window owner, Member[] roster)
    {
        var (dialog, panel, buttons) = Create(owner, "项目小队", 760, 660);
        Label(panel, "共同目标", true);
        var goal = Box(panel, multi: true);
        Label(panel, "规划与汇总成员");
        var planner = new ComboBox { ItemsSource = roster, SelectedIndex = 0, Width = 160, HorizontalAlignment = HorizontalAlignment.Left };
        panel.Children.Add(planner);
        var autoModel = new CheckBox { Content = "Orchestrator 自动选模", Margin = new Thickness(0, 4, 0, 10) };
        panel.Children.Add(autoModel);
        Label(panel, "手动分工", true);
        Label(panel, "留空时自动规划。依赖填此前步骤编号，多个编号用逗号分隔。手动分工可单独允许 Codex 写入。");
        var rows = new StackPanel();
        panel.Children.Add(rows);
        var inputs = new List<(ComboBox Owner, TextBox Task, TextBox Dependencies, CheckBox Write)>();
        Button(panel, "添加步骤", () =>
        {
            if (inputs.Count >= 12)
                return;
            var row = new StackPanel { Margin = new Thickness(0, 3, 0, 6) };
            rows.Children.Add(row);
            Label(row, $"步骤 {inputs.Count + 1} · 分工说明");
            var task = Box(row);
            var options = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
            row.Children.Add(options);
            var member = new ComboBox { Width = 135, ItemsSource = roster, SelectedIndex = 0 };
            options.Children.Add(member);
            Label(options, "依赖");
            var dependencies = Box(options);
            dependencies.Width = 90;
            dependencies.Margin = new Thickness(5, 0, 9, 0);
            var write = new CheckBox { Content = "允许 Codex 写入", IsEnabled = roster[0] == Member.Codex, Margin = new Thickness(0, 7, 0, 0) };
            options.Children.Add(write);
            member.SelectionChanged += (_, _) =>
            {
                write.IsEnabled = member.SelectedItem is Member.Codex;
                if (!write.IsEnabled)
                    write.IsChecked = false;
            };
            inputs.Add((member, task, dependencies, write));
        });
        Button(panel, "移除最后一步", () =>
        {
            if (inputs.Count == 0)
                return;
            inputs.RemoveAt(inputs.Count - 1);
            rows.Children.RemoveAt(rows.Children.Count - 1);
        });
        var error = Label(panel, "");
        Cancel(dialog, buttons);
        TeamJob? result = null;
        Button(buttons, "交给小队", () =>
        {
            if (string.IsNullOrWhiteSpace(goal.Text))
            {
                error.Text = "请输入共同目标。";
                return;
            }

            try
            {
                var assignments = inputs.Select(row => new Assignment
                {
                    Owner = (Member)row.Owner.SelectedItem,
                    Task = row.Task.Text,
                    Dependencies = row.Dependencies.Text,
                    Write = row.Write.IsChecked == true
                });
                result = new TeamJob
                {
                    Goal = goal.Text.Trim(),
                    Planner = (Member)planner.SelectedItem,
                    AutoModel = autoModel.IsChecked == true,
                    Steps = inputs.Count > 0 ? TeamRunner.BuildPlan(assignments, roster) : []
                };
                dialog.DialogResult = true;
            }
            catch (InvalidDataException problem) { error.Text = problem.Message; }
        }, true);
        return dialog.ShowDialog() == true ? result : null;
    }

    public static TeamJob? Jobs(Window owner, List<TeamJob> jobs, bool archived)
    {
        var (dialog, panel, buttons) = Create(owner, "本会话的小队任务", 750, 585);
        if (jobs.Count == 0)
            Label(panel, "当前会话没有小队任务。");
        var list = new ListBox { ItemsSource = jobs.AsEnumerable().Reverse().ToArray(), Height = 130 };
        panel.Children.Add(list);
        var detail = Box(panel, multi: true);
        detail.IsReadOnly = true;
        detail.Height = 272;
        Cancel(dialog, buttons, "关闭");
        var retry = Button(buttons, "继续未完成步骤", () => dialog.DialogResult = true, true);
        retry.IsEnabled = false;
        list.SelectionChanged += (_, _) =>
        {
            if (list.SelectedItem is not TeamJob job)
                return;
            retry.IsEnabled = !archived && job.State != "已完成";
            var steps = job.Steps.Select((step, index) =>
                $"步骤 {index + 1} · {step.Owner} · {step.Model ?? "待选模"}\n{step.Task}\n{step.Result?.Text ?? "待完成"}");
            detail.Text = job.Goal + "\n\n" + string.Join("\n\n", steps) +
                (job.Summary is { } summary ? "\n\n总结\n" + summary.Text : "");
        };
        if (jobs.Count > 0)
            list.SelectedIndex = 0;
        return dialog.ShowDialog() == true ? list.SelectedItem as TeamJob : null;
    }
}
