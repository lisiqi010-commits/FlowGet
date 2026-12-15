using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using H = Avalonia.Layout.HorizontalAlignment;
using V = Avalonia.Layout.VerticalAlignment;

namespace FlowGet.Mac;

internal sealed partial class MainWindow : Window
{
    private static readonly IBrush Ink = Brush.Parse("#182D32"), Muted = Brush.Parse("#596E73"),
        Accent = Brush.Parse("#057C6D"), Pale = Brush.Parse("#DDF2EC"), Line = Brush.Parse("#E4EBEB"),
        Warning = Brush.Parse("#AC462B"), Rail = Brush.Parse("#F4F8F8");
    private static readonly string[] Titles = ["全部任务", "下载中", "已暂停", "已完成", "下载失败"];
    private static readonly string[] Icons =
    [
        "M2 2H10V10H2Z M14 2H22V10H14Z M2 14H10V22H2Z M14 14H22V22H14Z",
        "M10.5 1H13.5V13L18 8.5L20 10.5L12 18.5L4 10.5L6 8.5L10.5 13Z M3 20H21V23H3Z",
        "M5 3H10V21H5Z M14 3H19V21H14Z",
        "M1 12L3 10L9 16L21 4L23 6L9 20Z",
        "M12 1L24 22H0Z M11 8V15H13V8Z M11 17V19H13V17Z"
    ];
    private readonly DownloadQueue queue;
    private readonly Action quit;
    private readonly Button[] nav = new Button[Titles.Length];
    private readonly TextBlock[] counts = new TextBlock[Titles.Length];
    private readonly TextBlock heading = Text(Titles[0],24, bold:true), speed = Text("0 B/s",21,bold:true),
        folder = Text("",13,Muted), chromeDot = Text("●",13,Muted), message = Text("",13,Brushes.White),
        emptyTitle = Text("",19,bold:true), emptyHint = Text("",14,Muted);
    private readonly TextBox search = new() { Watermark = "搜索文件或网站", Width = 188, CornerRadius = new(8) };
    private readonly ListBox list = new() { Background = Brushes.Transparent, BorderThickness = new(0), Padding = new(0) };
    private readonly DispatcherTimer tick = new() { Interval = TimeSpan.FromSeconds(1) },
        hideMessage = new() { Interval = TimeSpan.FromSeconds(4) };
    private readonly Button pauseAll, clearDone, emptyAction;
    private readonly Border toast;
    private readonly StackPanel empty;
    private int section;
    private bool connected;

    internal MainWindow(DownloadQueue queue, Action quit)
    {
        this.queue = queue;
        this.quit = quit;
        Width = 1000;
        Height = 650;
        MinWidth = 830;
        MinHeight = 500;
        Title = "轻舟下载";
        Background = Brushes.White;
        Foreground = Ink;
        RequestedThemeVariant = ThemeVariant.Light;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        var add = ActionButton("＋  新建下载", () => NewDownload(), true);
        ToolTip.SetTip(add, "新建下载   ⌘N");
        search.TextChanged += (_, _) => Refresh();
        var top = Columns("*,Auto,14,Auto", heading, search, new Border(), add);
        top.Margin = new(26,23,26,16);
        pauseAll = ActionButton("全部暂停", () => queue.Change(null, queue.Data.Items.Any(j => j.CanPause)));
        clearDone = ActionButton("清除已完成", ClearHistory);
        var location = ActionButton(folder, () => MacFiles.RevealFolder(queue.Data.Folder), plain:true);
        location.HorizontalAlignment = H.Stretch;
        location.HorizontalContentAlignment = H.Left;
        ToolTip.SetTip(location, "在访达中打开默认下载目录");
        var foot = new Border
        {
            BorderBrush = Line, BorderThickness = new(0,1,0,0), Padding = new(18,13),
            Child = Columns("*,10,Auto,10,Auto", location, new Border(), clearDone, new Border(), pauseAll)
        };
        // Virtualized macOS rows briefly lose their item while being recycled.
        list.ItemTemplate = new FuncDataTemplate<Job>((job, _) => job is null ? new Border() : Row(job));
        list.Styles.Add(new Style(x => x.OfType<ListBoxItem>())
        {
            Setters =
            {
                new Setter(ListBoxItem.HorizontalContentAlignmentProperty, H.Stretch),
                new Setter(ListBoxItem.PaddingProperty, new Thickness(0)),
                new Setter(ListBoxItem.MarginProperty, new Thickness(10,0))
            }
        });
        emptyAction = ActionButton("", EmptyClick, true);
        emptyAction.HorizontalAlignment = H.Center;
        empty = Vertical(10, Logo(68), emptyTitle, emptyHint, emptyAction);
        empty.HorizontalAlignment = H.Center;
        empty.VerticalAlignment = V.Center;
        emptyHint.Margin = new(0,0,0,10);
        foreach (var child in empty.Children) child.HorizontalAlignment = H.Center;
        var main = new DockPanel();
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(foot, Dock.Bottom);
        main.Children.Add(top);
        main.Children.Add(foot);
        main.Children.Add(new Grid { Children = { list, empty } });
        toast = new Border
        {
            IsVisible = false, IsHitTestVisible = false, Background = Ink, MaxWidth = 575,
            Margin = new(12,0,12,74), Padding = new(18,12), CornerRadius = new(10),
            VerticalAlignment = V.Bottom, HorizontalAlignment = H.Center, Child = message
        };
        message.TextWrapping = TextWrapping.Wrap;
        main.Background = Brushes.White;
        Content = Columns("202,*", Sidebar(), new Grid { Children = { main, toast } });
        queue.Changed += Refresh;
        queue.Notice += Notify;
        hideMessage.Tick += (_,_) => { hideMessage.Stop(); toast.IsVisible = false; };
        tick.Tick += (_,_) => UpdateSpeed();
        Opened += (_,_) => { tick.Start(); UpdateSpeed(); Refresh(); };
        Closed += (_,_) =>
        {
            hideMessage.Stop();
            tick.Stop();
            queue.Changed -= Refresh;
            queue.Notice -= Notify;
        };
        KeyDown += Hotkeys;
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, (_, args) =>
        {
            args.DragEffects = args.DataTransfer.Contains(DataFormat.Text) ? DragDropEffects.Copy : DragDropEffects.None;
            args.Handled = true;
        });
        AddHandler(DragDrop.DropEvent, (_, args) =>
        {
            if (args.DataTransfer.TryGetText() is { } text) NewDownload(text);
            args.Handled = true;
        });
        Refresh();
    }

    private Border Sidebar()
    {
        var logo = Columns("40,10,*", Logo(38), new Border(), Text("轻舟下载",20,bold:true));
        logo.Margin = new(10,8,0,24);
        var groups = Vertical(4, logo);
        for (int i = 0; i < Titles.Length; i++)
        {
            int index = i;
            counts[i] = Text("",13,Muted);
            var icon = new PathIcon { Data = StreamGeometry.Parse(Icons[i]), Width = 15, Height = 15 };
            var cell = Columns("20,10,*,Auto",icon,new Border(),Text(Titles[i]),counts[i]);
            nav[i] = SidebarButton(cell, () => { section = index; Refresh(); });
            groups.Children.Add(nav[i]);
        }
        var connect = new PathIcon
        {
            Data = StreamGeometry.Parse("M2 2H22V22H2Z M4 8V20H20V8Z M4 4V6H20V4Z"),
            Width = 16, Height = 16, Foreground = Muted
        };
        var adjust = new PathIcon
        {
            Data = StreamGeometry.Parse("M1 5H6V2H10V5H23V7H10V10H6V7H1Z M1 17H14V14H18V17H23V19H18V22H14V19H1Z"),
            Width = 16, Height = 16, Foreground = Muted
        };
        var chrome = SidebarButton(Columns("20,10,*,Auto",connect,new Border(),Text("Chrome 接管"),chromeDot), Chrome);
        var settings = SidebarButton(Columns("20,10,*",adjust,new Border(),Text("下载设置")), Settings);
        var tools = Vertical(4, chrome, settings,
            new Border
            {
                Padding = new(12,15,12,3), BorderBrush = Line, BorderThickness = new(0,1,0,0),
                Margin = new(0,8,0,0), Child = Vertical(3,Text("当前速度",12,Muted),speed)
            });
        DockPanel.SetDock(tools,Dock.Bottom);
        return new Border
        {
            Padding = new(14,16), Background = Rail, BorderBrush = Line, BorderThickness = new(0,0,1,0),
            Child = new DockPanel { Children = { tools, groups } }
        };
    }

    private Button SidebarButton(Control content, Action run)
    {
        var button = ActionButton(content, run, plain:true);
        button.Padding = new(12,10);
        button.HorizontalAlignment = H.Stretch;
        button.HorizontalContentAlignment = H.Stretch;
        return button;
    }

    private static Image Logo(int size)
    {
        using var stream = AssetLoader.Open(new Uri("avares://FlowGet/Assets/logo.png"));
        return new Image { Width = size, Height = size, Source = new Bitmap(stream) };
    }

    private static TextBlock Text(string value, double size = 14, IBrush? color = null, bool bold = false)
        => new()
        {
            Text = value, FontSize = size, VerticalAlignment = V.Center, TextTrimming = TextTrimming.CharacterEllipsis,
            FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal, Foreground = color ?? Ink
        };

    private static StackPanel Vertical(double spacing, params Control[] children)
    {
        var panel = new StackPanel { Spacing = spacing };
        foreach (var child in children) panel.Children.Add(child);
        return panel;
    }

    private static Grid Columns(string widths, params Control[] children)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(widths) };
        for (int i = 0; i < children.Length; i++)
        {
            Grid.SetColumn(children[i], i);
            grid.Children.Add(children[i]);
        }
        return grid;
    }

    private Button ActionButton(object content, Action run, bool primary = false, bool plain = false)
    {
        var button = new Button
        {
            Content = content, VerticalAlignment = V.Center, HorizontalContentAlignment = H.Center,
            CornerRadius = new(8), Padding = new(primary ? 16 : 11, primary ? 9 : 7), FontSize = 13,
            Background = primary ? Accent : plain ? Brushes.Transparent : Rail,
            BorderBrush = primary || plain ? Brushes.Transparent : Line,
            Foreground = primary ? Brushes.White : Ink
        };
        if (primary) StylePrimary(button);
        button.Click += (_, _) => Safely(run);
        return button;
    }

    private static void StylePrimary(Button button, bool destructive = false)
    {
        if (!button.Classes.Contains("accent")) button.Classes.Add("accent");
        var fill = destructive ? Warning : Accent;
        button.Resources["AccentButtonBackground"] = button.Background = fill;
        button.Resources["AccentButtonBorderBrush"] = fill;
        button.Resources["AccentButtonBackgroundPointerOver"] = Brush.Parse(destructive ? "#96381F" : "#046C60");
        button.Resources["AccentButtonBackgroundPressed"] = Brush.Parse(destructive ? "#7D2A14" : "#05574F");
    }

    private void Safely(Action action)
    {
        try { action(); }
        catch (Exception ex) { Notify(ex.Message); }
    }

    private Border Row(Job job)
    {
        var name = Text(job.Name,15,bold:true);
        var info = Text("",12,Muted);
        var label = Text("",13,Accent);
        label.HorizontalAlignment = H.Center;
        var progress = new ProgressBar
        {
            Minimum = 0, Maximum = 100, Height = 4, Foreground = Accent, Background = Line,
            VerticalAlignment = V.Center
        };
        var badge = Text("",11,job.Video ? Accent : Brush.Parse("#346BAA"),true);
        badge.HorizontalAlignment = H.Center;
        var tile = new Border
        {
            Child = badge, CornerRadius = new(11), Background = job.Video ? Pale : Brush.Parse("#EAF2FC"),
            Height = 44, Width = 46, VerticalAlignment = V.Center, HorizontalAlignment = H.Left
        };
        var action = ActionButton("", () =>
        {
            if (job.Completed) MacFiles.Reveal(job);
            else if (job.State != Phase.Stopping) queue.Change(job, job.CanPause);
        });
        action.HorizontalAlignment = H.Stretch;
        Button? more = null;
        more = ActionButton("•••", () => More(job, more!), plain:true);
        AutomationProperties.SetName(more,"更多操作");
        var details = Vertical(6,name,progress,info);
        details.VerticalAlignment = V.Center;
        var row = new Border
        {
            Child = Columns("59,*,83,82,44", tile, details, label, action, more),
            Padding = new(13,15,3,15), BorderThickness = new(0,0,0,1), BorderBrush = Line
        };
        void Update()
        {
            if (job.Name != name.Text || string.IsNullOrEmpty(badge.Text))
            {
                name.Text = job.Name;
                var ext = Path.GetExtension(job.Name).TrimStart('.');
                badge.Text = ext.Length is > 0 and <= 5 ? ext.ToUpperInvariant() : job.Video ? "视频" : "文件";
            }
            ToolTip.SetTip(details, job.Info);
            progress.IsVisible = !job.Completed && !job.Failed;
            progress.IsIndeterminate = job.Busy;
            progress.Value = job.Percent;
            info.Text = job.Detail;
            label.Text = job.Label;
            label.Foreground = job.Failed ? Warning : job.State == Phase.Paused ? Muted : Accent;
            info.Foreground = job.Failed ? Warning : Muted;
            action.Content = job.Primary;
            action.IsEnabled = job.State != Phase.Stopping && job.Accepted;
            more.IsEnabled = job.Accepted;
        }
        void Updated(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => Update();
        row.AttachedToVisualTree += (_,_) => { job.PropertyChanged += Updated; Update(); };
        row.DetachedFromVisualTree += (_,_) => job.PropertyChanged -= Updated;
        return row;
    }

    private void More(Job job, Button anchor)
    {
        var menu = new MenuFlyout();
        void Item(string title, Action run)
        {
            var item = new MenuItem { Header = title };
            item.Click += (_,_) => Safely(run);
            menu.Items.Add(item);
        }
        if (job.Completed) Item("打开文件", () => MacFiles.Open(job));
        Item("打开保存目录", () => MacFiles.RevealFolder(job.Folder));
        if (!job.Completed) Item("复制下载链接", () => CopyLink(job));
        if (job.Failed) Item("查看失败原因", () => Notify(job.Error));
        Item(job.Completed ? "移除记录" : "移除任务", () => Remove(job));
        menu.ShowAt(anchor);
    }

    private static int Group(Job j) => j.State switch
    {
        Phase.Active or Phase.Queued => 1,
        Phase.Paused or Phase.Stopping => 2,
        Phase.Done => 3,
        _ => 4
    };

    private void Refresh()
    {
        var jobs = queue.Data.Items;
        heading.Text = Titles[section];
        for (int i = 0; i < Titles.Length; i++)
        {
            counts[i].Text = (i == 0 ? jobs.Count : jobs.Count(j => Group(j) == i)).ToString();
            nav[i].Background = section == i ? Pale : Brushes.Transparent;
            nav[i].Foreground = section == i ? Accent : Muted;
            counts[i].Foreground = nav[i].Foreground;
        }
        string term = search.Text?.Trim() ?? "";
        var filtered = jobs.Where(j => (section == 0 || section == Group(j)) &&
            (j.Name.Contains(term,StringComparison.OrdinalIgnoreCase) || j.Source.Contains(term,StringComparison.OrdinalIgnoreCase))).ToArray();
        if (list.ItemsSource is not Job[] old || !old.SequenceEqual(filtered)) list.ItemsSource = filtered;
        empty.IsVisible = filtered.Length == 0;
        list.IsVisible = !empty.IsVisible;
        bool first = jobs.Count == 0 && section == 0 && term == "";
        emptyTitle.Text = first ? "还没有下载任务" : term != "" ? "没有匹配的任务" : "这里还没有任务";
        emptyHint.Text = first ? "按 ⌘V 粘贴链接，或直接拖入网页链接" : "试试其他关键词，或查看全部下载。";
        emptyAction.Content = !first ? "查看全部任务" : connected ? "新建下载" : "连接 Chrome";
        pauseAll.IsEnabled = jobs.Any(j => j.CanPause || j.State == Phase.Paused);
        pauseAll.Content = !pauseAll.IsEnabled || jobs.Any(j => j.CanPause) ? "全部暂停" : "全部继续";
        clearDone.IsEnabled = jobs.Any(j => j.Completed);
        folder.Text = "下载目录   " + queue.Data.Folder;
    }

    private void EmptyClick()
    {
        if (section != 0 || !string.IsNullOrWhiteSpace(search.Text)) { ResetFilter(); return; }
        if (connected) NewDownload(); else Chrome();
    }

    private void ResetFilter()
    {
        section = 0;
        search.Clear();
        Refresh();
    }

    private void UpdateSpeed()
    {
        if (!IsVisible) return;
        speed.Text = Job.Size(queue.Data.Items.Sum(j => j.Speed)) + "/s";
        bool live = File.Exists(Bridge.Stamp) && Bridge.Registered();
        chromeDot.Foreground = live ? Accent : Brushes.DarkGoldenrod;
        if (live != connected) { connected = live; Refresh(); }
    }

    private void Notify(string text)
    {
        message.Text = text;
        toast.IsVisible = true;
        hideMessage.Stop();
        hideMessage.Start();
    }

    internal void Reveal()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        UpdateSpeed();
        Refresh();
    }

    private void Hotkeys(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.Meta) return;
        switch (e.Key)
        {
            case Key.F: search.Focus(); search.SelectAll(); break;
            case Key.N: NewDownload(); break;
            case Key.V when !search.IsKeyboardFocusWithin: NewDownload(paste:true); break;
            case Key.Q: quit(); break;
            case Key.OemComma: Settings(); break;
            default: return;
        }
        e.Handled = true;
    }
}
