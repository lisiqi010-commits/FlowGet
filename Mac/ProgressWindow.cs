using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;

namespace FlowGet.Mac;

internal sealed class ProgressWindow : Window
{
    static readonly IBrush Ink = Brush.Parse("#182D32"), Soft = Brush.Parse("#536D72"),
        Teal = Brush.Parse("#057C6D"), Warn = Brush.Parse("#A23B20");
    readonly DownloadQueue queue;
    readonly List<Job> items = [];
    readonly TextBlock heading = Label(14, Teal), file = Label(16, Ink),
        detail = Label(12, Soft), position = Label(12, Soft);
    readonly ProgressBar bar = new() { Height = 5, Foreground = Teal, Background = Brush.Parse("#D9EAE7"), Maximum = 100 };
    readonly StackPanel paging = Row(), actions = Row();
    readonly Button change, manage, open, reveal, dismiss;
    readonly DispatcherTimer refresh = new() { Interval = TimeSpan.FromMilliseconds(180) };
    Job? selected;
    string warning = "";
    bool stopped;

    static TextBlock Label(double size, IBrush color) => new() {
        FontSize = size, Foreground = color, VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1
    };
    static StackPanel Row() => new() { Orientation = Orientation.Horizontal, Spacing = 7 };
    static Button Choice(string text, Action act, bool primary = false)
    {
        var b = new Button {
            Content = text, CornerRadius = new CornerRadius(7), Height = 30, FontSize = 13,
            VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center, BorderThickness = new Thickness(0),
            Background = primary ? Teal : Brush.Parse("#EDF5F3"),
            Foreground = primary ? Brushes.White : Ink, Padding = new Thickness(10, 2)
        };
        b.Click += (_, _) => act();
        return b;
    }

    internal ProgressWindow(DownloadQueue tasks, Action showManager)
    {
        queue = tasks;
        Width = 412; Height = 184;
        Title = "轻舟下载";
        WindowStartupLocation = WindowStartupLocation.Manual;
        CanResize = false;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        SystemDecorations = SystemDecorations.None;
        Background = Brushes.Transparent;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        heading.FontWeight = file.FontWeight = FontWeight.SemiBold;
        var header = new DockPanel { LastChildFill = true };
        using var stream = AssetLoader.Open(new Uri("avares://FlowGet/Assets/logo.png"));
        var icon = new Image { Source = new Bitmap(stream), Width = 24, Height = 24, Margin = new Thickness(0, 0, 8, 0) };
        DockPanel.SetDock(icon, Dock.Left);
        header.Children.Add(icon);
        var close = Choice("×", Dismiss);
        ToolTip.SetTip(close, "隐藏进度，完成后仍会提醒");
        DockPanel.SetDock(close, Dock.Right);
        header.Children.Add(close);
        paging.Children.Add(Choice("‹", () => Step(-1)));
        paging.Children.Add(position);
        paging.Children.Add(Choice("›", () => Step(1)));
        paging.Margin = new Thickness(0,0,8,0);
        DockPanel.SetDock(paging, Dock.Right);
        header.Children.Add(paging);
        header.Children.Add(heading);
        detail.MaxLines = 2;
        detail.TextWrapping = TextWrapping.Wrap;
        detail.Height = 34;
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        change = Choice("暂停", () =>
        {
            if (selected is { Completed: false, State: not Phase.Stopping } j) queue.Change(j, j.CanPause);
            UpdateCard();
        }, true);
        manage = Choice("查看任务", () => { Dismiss(); showManager(); });
        open = Choice("打开文件", () => UseFile(MacFiles.Open), true);
        reveal = Choice("打开文件夹", () => UseFile(MacFiles.Reveal));
        dismiss = Choice("关闭", Dismiss);
        foreach (var b in new[] { change, manage, open, reveal, dismiss }) actions.Children.Add(b);
        var body = new StackPanel { Spacing = 7, Children = { header, file, bar, detail, actions } };
        Content = new Border {
            Child = body, Padding = new Thickness(17,12), CornerRadius = new CornerRadius(15),
            Background = Brushes.White, BorderThickness = new Thickness(1), BorderBrush = Brush.Parse("#D5E5E2")
        };
        refresh.Tick += (_, _) => UpdateCard();
        queue.Present += Present;
        queue.Changed += Prune;
        Closing += (_, e) => { if (!stopped) { e.Cancel = true; Dismiss(); } };
    }

    void Place()
    {
        if (Screens.Primary is not { } screen) return;
        var area = screen.WorkingArea;
        Position = new PixelPoint(Math.Max(area.X, area.Right - (int)((Width + 14) * screen.Scaling)),
            Math.Max(area.Y, area.Bottom - (int)((Height + 12) * screen.Scaling)));
    }

    void Present(Job job)
    {
        if (stopped || queue.Closing || !job.Accepted || job.Removing) return;
        if (!items.Contains(job)) items.Add(job);
        if (selected == null || job == selected || (!IsPointerOver && (job.Completed || job.Failed ||
                selected is { Completed: false, Failed: false }))) Select(job);
        else UpdateCard();
        if (IsVisible) return;
        Place();
        Show();
        Place();
        refresh.Start();
    }

    void Select(Job? j)
    {
        selected = j;
        warning = "";
        if (j == null) { refresh.Stop(); Hide(); return; }
        UpdateCard();
    }

    void UpdateCard()
    {
        if (selected is not { } j) return;
        heading.Text = j.MiniTitle;
        heading.Foreground = j.Failed ? Warn : Teal;
        Title = "轻舟下载 · " + j.MiniTitle;
        if (file.Text != j.Name) { file.Text = j.Name; ToolTip.SetTip(file, j.Name); }
        paging.IsVisible = items.Count > 1;
        position.Text = $"{items.IndexOf(j) + 1} / {items.Count}";
        detail.Foreground = warning.Length > 0 || j.Failed ? Warn : Soft;
        detail.Text = warning.Length > 0 ? warning : j.MiniDetail;
        bar.IsIndeterminate = j.Busy;
        bar.Value = j.Percent;
        bar.Foreground = j.Failed ? Warn : Teal;
        change.Content = j.Primary;
        change.IsEnabled = j.State != Phase.Stopping;
        manage.IsVisible = change.IsVisible = !j.Completed;
        reveal.IsVisible = open.IsVisible = j.Completed;
        dismiss.IsVisible = j.Completed || j.Failed;
    }

    void Step(int delta)
    {
        if (selected != null && items.Count > 0) Select(items[(items.IndexOf(selected) + delta + items.Count) % items.Count]);
    }
    void Dismiss()
    {
        if (selected == null) return;
        int index = items.IndexOf(selected);
        items.Remove(selected);
        Select(items.Count == 0 ? null : items[Math.Clamp(index, 0, items.Count - 1)]);
    }
    void Prune()
    {
        if (items.RemoveAll(j => j.Removing || !queue.Data.Items.Contains(j)) > 0)
            Select(selected != null && items.Contains(selected) ? selected : items.FirstOrDefault());
    }
    void UseFile(Action<Job> act)
    {
        if (selected is not { Completed: true } j) return;
        try { act(j); Dismiss(); }
        catch (Exception e) { warning = e.Message; UpdateCard(); }
    }
    internal void Stop()
    {
        stopped = true;
        queue.Present -= Present;
        queue.Changed -= Prune;
        items.Clear();
        refresh.Stop();
        Close();
    }
}
