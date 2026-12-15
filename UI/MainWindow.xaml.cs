using System.ComponentModel;
using System.Diagnostics;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace FlowGet;

public partial class MainWindow : Window
{
    private readonly DownloadQueue queue;
    private readonly DispatcherTimer everySecond = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer hideToast = new() { Interval = TimeSpan.FromSeconds(3) };
    private Forms.NotifyIcon? tray;
    private bool quitting;
    private bool connected;
    private string dialog = "";
    private bool ready;
    private readonly TransferPopup? popup;
    private int hiddenIdle;

    internal MainWindow(DownloadQueue queue, bool testMode)
    {
        this.queue = queue;
        InitializeComponent();
        Slots.ItemsSource = Enumerable.Range(1, 6);
        Threads.ItemsSource = new[] { 1, 2, 4, 6, 8, 12, 16 };
        queue.Changed += Refresh;
        queue.Notice += Notify;
        hideToast.Tick += (_, _) => { Toast.Visibility = Visibility.Collapsed; hideToast.Stop(); };
        everySecond.Tick += (_, _) => Tick();
        everySecond.Start();
        if (!testMode)
        {
            popup = new TransferPopup(queue, Reveal);
            tray = new Forms.NotifyIcon
            {
                Text = "轻舟下载",
                Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!),
                ContextMenuStrip = new Forms.ContextMenuStrip()
            };
            tray.ContextMenuStrip.Items.Add("显示轻舟下载", null, (_,_) => Reveal());
            tray.ContextMenuStrip.Items.Add("暂停并退出", null, async (_,_) => await Quit());
            tray.DoubleClick += (_,_) => Reveal();
        }
        IsVisibleChanged += (_, _) =>
        {
            hiddenIdle = 0;
            if (tray != null) tray.Visible = !IsVisible && !quitting;
        };
        ready = true;
        Tick();
        All.IsChecked = true;
        Refresh();
    }

    private void Tick()
    {
        if (tray != null && tray.Visible && !IsVisible && popup?.IsVisible != true && !queue.HasWork)
        {
            if (++hiddenIdle >= 20) { _ = Quit(); return; }
        }
        else hiddenIdle = 0;
        Rate.Text = Job.Size(queue.Data.Items.Sum(j => j.Speed)) + "/s";
        var reached = File.Exists(Bridge.Stamp) && Bridge.Registered();
        if (reached != connected)
        {
            connected = reached;
            ChromeDot.Fill = (Brush)new BrushConverter().ConvertFrom(connected ? "#0FA585" : "#E2A044")!;
            Refresh();
        }
        if (dialog == "chrome")
        {
            BridgeStatus.Text = connected ? "已与 Chrome 通信。播放网页视频后，点击帆船图标即可选择下载。"
                : Bridge.Registered() ? "本机连接已准备好，等待 Chrome 加载扩展。" : "首次使用时需要连接本机程序并加载一次扩展。";
        }
    }

    private void Refresh()
    {
        if (!ready) return;
        var items = queue.Data.Items;
        var filter = new[] { All, Active, Paused, Done, Failed }.FirstOrDefault(b => b.IsChecked == true) ?? All;
        bool Matches(Job job, RadioButton b) => b == All || b == Active && job.CanPause ||
            b == Paused && job.State is Phase.Paused or Phase.Stopping || b == Done && job.Completed || b == Failed && job.Failed;
        foreach (var b in new[] { All, Active, Paused, Done, Failed })
            b.DataContext = items.Count(j => Matches(j, b));
        PauseAll.IsEnabled = items.Any(j => j.CanPause || j.State == Phase.Paused);
        PauseAll.Content = items.Any(j => j.CanPause) || !PauseAll.IsEnabled ? "全部暂停" : "全部继续";
        ClearDone.Visibility = items.Any(j => j.Completed) ? Visibility.Visible : Visibility.Collapsed;
        Folder.Text = queue.Data.Folder;
        Heading.Text = filter.Content.ToString();
        string search = Search.Text.Trim();
        var visible = items.Where(j => Matches(j, filter) && (j.Name.Contains(search, StringComparison.OrdinalIgnoreCase) ||
            j.Source.Contains(search, StringComparison.OrdinalIgnoreCase))).ToList();
        if (Rows.ItemsSource is not List<Job> old || !old.SequenceEqual(visible)) Rows.ItemsSource = visible;
        Empty.Visibility = visible.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        bool first = filter == All && search.Length == 0;
        EmptyTitle.Text = !first ? search.Length == 0 ? "这里还没有任务" : "没有找到匹配的任务"
            : connected ? "准备好接收下载了" : "让轻舟接手 Chrome 下载";
        EmptyBody.Text = !first ? "可以返回全部任务，或新建下载。" : connected ?
            "在 Chrome 点击下载链接，或播放视频后点帆船图标选择下载。" : "连接一次，以后点击网页里的下载链接即可。";
        EmptyAction.Content = !first ? "查看全部任务" : connected ? "新建下载" : "连接 Chrome";
        EmptyTip.Visibility = first ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Filter(object sender, RoutedEventArgs e) => Refresh();
    private void SearchText(object sender, TextChangedEventArgs e) => Refresh();
    private void EmptyClick(object sender, RoutedEventArgs e)
    {
        if (All.IsChecked != true || Search.Text.Trim().Length > 0) { Search.Clear(); All.IsChecked = true; }
        else if (connected) NewTask(sender, e);
        else OpenChrome(sender, e);
    }

    private void Notify(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        ToastText.Text = message;
        Toast.Visibility = Visibility.Visible;
        hideToast.Stop();
        hideToast.Start();
    }

    private void ShowDialogPane(string kind, string input = "")
    {
        dialog = kind;
        DialogTitle.Text = kind switch { "new" => "新建下载", "chrome" => "连接 Chrome", _ => "下载设置" };
        Confirm.Content = kind switch { "new" => "开始下载", "chrome" => "复制路径并打开 Chrome", _ => "保存设置" };
        Secondary.Content = kind == "chrome" ? "打开扩展目录" : "取消";
        LinksPanel.Visibility = kind == "new" ? Visibility.Visible : Visibility.Collapsed;
        ChromePanel.Visibility = kind == "chrome" ? Visibility.Visible : Visibility.Collapsed;
        OptionsPanel.Visibility = kind == "settings" ? Visibility.Visible : Visibility.Collapsed;
        PathPanel.Visibility = kind == "chrome" ? Visibility.Collapsed : Visibility.Visible;
        PathLabel.Text = kind == "settings" ? "默认下载目录" : "保存位置";
        DirectoryText.Text = queue.Data.Folder;
        ExtDir.Text = Bridge.ExtensionPath;
        Slots.SelectedItem = queue.Data.Slots;
        Threads.SelectedItem = queue.Data.Threads;
        FileTitle.Clear();
        Links.Text = input;
        Links.CaretIndex = input.Length;
        Error.Text = "";
        Toast.Visibility = Visibility.Collapsed;
        Overlay.Visibility = Visibility.Visible;
        Shell.IsEnabled = false;
        Tick();
        if (kind == "new") Links.Focus(); else Confirm.Focus();
    }

    private static string ClipboardLinks()
    {
        try
        {
            var value = Clipboard.GetText().Trim();
            return value.Length <= 500000 && value.Split('\n').Any(v => LocalData.IsLink(v.Trim())) ? value : "";
        }
        catch { return ""; }
    }
    private void NewTask(object sender, RoutedEventArgs e) => ShowDialogPane("new", ClipboardLinks());
    private void OpenChrome(object sender, RoutedEventArgs e) => ShowDialogPane("chrome");
    private void Settings(object sender, RoutedEventArgs e) => ShowDialogPane("settings");
    private void HidePane()
    {
        Overlay.Visibility = Visibility.Collapsed;
        dialog = "";
        Links.Clear();
        Shell.IsEnabled = true;
        Focus();
    }
    private void Dismiss(object sender, RoutedEventArgs e) => HidePane();
    private void Browse(object sender, RoutedEventArgs e)
    {
        using var picker = new Forms.FolderBrowserDialog { SelectedPath = DirectoryText.Text, Description = "选择下载目录", UseDescriptionForTitle = true };
        if (picker.ShowDialog() == Forms.DialogResult.OK) DirectoryText.Text = picker.SelectedPath;
    }
    private void SecondaryAction(object sender, RoutedEventArgs e)
    {
        if (dialog == "chrome") { RevealFolder(Bridge.ExtensionPath); return; }
        HidePane();
    }
    private void Commit(object sender, RoutedEventArgs e)
    {
        try
        {
            if (dialog == "chrome")
            {
                Bridge.Register();
                Clipboard.SetText(Bridge.ExtensionPath);
                var chrome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Google", "Chrome", "Application", "chrome.exe");
                Process.Start(new ProcessStartInfo(File.Exists(chrome) ? chrome : "chrome.exe", "chrome://extensions/") { UseShellExecute = true });
                Tick();
                Notify("扩展路径已复制，在「加载已解压的扩展程序」中粘贴");
                return;
            }
            var path = DirectoryText.Text.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(path)) throw new IOException("请选择完整的保存路径。");
            path = Path.GetFullPath(path);
            if (dialog == "new")
            {
                var urls = Links.Text.Split(new[] { '\r', '\n' }, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (urls.Length == 0 || urls.Length > 200) throw new IOException("请粘贴 1 到 200 条链接，每行一条。");
                int bad = Array.FindIndex(urls, u => !LocalData.IsLink(u));
                if (bad != -1) throw new IOException($"第 {bad+1} 条链接无效，请填写 HTTP 或 HTTPS 文件直链。");
                Directory.CreateDirectory(path);
                int count = queue.Add(urls, path, urls.Length == 1 ? FileTitle.Text.Trim() : "");
                if (count == 0) throw new IOException("未添加任务，请检查链接是否已在队列中，以及是否可以保存记录。");
                Search.Clear();
                All.IsChecked = true;
                Notify(count == urls.Length ? $"已添加 {count} 个下载任务" : $"已添加 {count} 个任务，跳过 {urls.Length-count} 条重复链接");
            }
            else
            {
                Directory.CreateDirectory(path);
                queue.Data.Folder = path;
                queue.Data.Slots = (int)Slots.SelectedItem;
                queue.Data.Threads = (int)Threads.SelectedItem;
                if (!queue.Save()) return;
                queue.Schedule();
                Notify("下载设置已保存");
            }
            HidePane();
        }
        catch (Exception ex) { Error.Text = ex.Message; }
    }

    private void ToggleAll(object sender, RoutedEventArgs e) => queue.Change(null, queue.Data.Items.Any(j => j.CanPause));
    private void ClearRecords(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this,"清除所有已完成的任务记录？已下载的文件会保留。","轻舟下载",MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        queue.Data.Items.RemoveAll(j => j.Completed);
        queue.Save(); Refresh();
    }
    private void MainAction(object sender, RoutedEventArgs e)
    {
        var job = (Job)((Button)sender).DataContext;
        if (job.Completed) Locate(job);
        else if (job.State != Phase.Stopping) queue.Change(job, job.CanPause);
    }
    private void ShowFolder(object sender, RoutedEventArgs e) => RevealFolder(queue.Data.Folder);
    private void RevealFolder(string path, bool select = false)
    {
        try { FileActions.Locate(path, select); }
        catch (Exception ex) { Notify(ex.Message); }
    }
    private void Locate(Job job) => RevealFolder(job.PathName, true);
    private void More(object sender, RoutedEventArgs e)
    {
        var btn = (Button)sender;
        var job = (Job)btn.DataContext;
        var menu = new ContextMenu { PlacementTarget = btn };
        void Add(string title, Action action)
        {
            var item = new MenuItem { Header = title, Padding = new Thickness(8,6,20,6) };
            item.Click += (_,_) => { try { action(); } catch (Exception ex) { Notify(ex.Message); } };
            menu.Items.Add(item);
        }
        if (job.Completed) Add("打开文件", () => FileActions.Open(job));
        Add("打开保存目录", () => RevealFolder(job.Folder));
        if (!job.Completed) Add("复制下载链接", () => { Clipboard.SetText(job.Url); Notify("链接已复制"); });
        if (job.Failed) Add("查看失败原因", () => MessageBox.Show(this, job.Error, "下载失败"));
        Add(job.Completed ? "移除记录" : "移除任务", () =>
        {
            if (job.Completed || MessageBox.Show(this, "移除「"+job.Name+"」并清理它的下载临时文件？", "轻舟下载",
                MessageBoxButton.OKCancel,MessageBoxImage.Question) == MessageBoxResult.OK) queue.Remove(job);
        });
        menu.IsOpen = true;
    }

    private void Hotkeys(object sender, KeyEventArgs e)
    {
        if (dialog.Length > 0)
        {
            if (e.Key == Key.Escape) { HidePane(); e.Handled = true; }
            if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control) { Commit(sender,e); e.Handled = true; }
            return;
        }
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        if (e.Key == Key.F) { Search.Focus(); Search.SelectAll(); e.Handled = true; }
        if (e.Key == Key.N || e.Key == Key.V && !Search.IsKeyboardFocused)
        {
            NewTask(sender,e);
            e.Handled = true;
        }
    }
    private void DragLinks(object sender, DragEventArgs e)
    {
        if (dialog != "") return;
        e.Effects = e.Data.GetDataPresent(DataFormats.UnicodeText) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }
    private void DropLinks(object sender, DragEventArgs e)
    {
        if (dialog == "" && e.Data.GetData(DataFormats.UnicodeText) is string text)
            ShowDialogPane("new", text.Trim());
    }
    private void Minimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void StateChangedWindow(object? sender, EventArgs e)
    {
        if (MaxBtn == null) return;
        MaxBtn.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
        Frame.Margin = new Thickness(WindowState == WindowState.Maximized ? 8 : 0);
    }
    private void CloseApp(object sender, RoutedEventArgs e) => Close();
    internal void Reveal()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }
    internal void BackgroundStart() { if (tray != null) tray.Visible = true; }
    private void ClosingWindow(object? sender, CancelEventArgs e)
    {
        if (quitting) return;
        e.Cancel = true;
        if (queue.HasWork)
        {
            Hide();
        }
        else Dispatcher.InvokeAsync(async () => await Quit());
    }

    internal async Task Quit()
    {
        if (quitting) return;
        quitting = true;
        everySecond.Stop();
        popup?.Stop();
        if (tray != null) { tray.Visible = false; tray.Dispose(); }
        await queue.Shutdown();
        Application.Current.Shutdown();
    }

    internal void RenderPreview()
    {
        void Save(string name)
        {
            Frame.Measure(new Size(Width,Height));
            Frame.Arrange(new Rect(0,0,Width,Height));
            Frame.UpdateLayout();
            var bitmap = new RenderTargetBitmap((int)Width,(int)Height,96,96,PixelFormats.Pbgra32);
            bitmap.Render(Frame);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var file = File.Create(Path.Combine(LocalData.Root, name+".png"));
            encoder.Save(file);
        }
        Save("main");
        ShowDialogPane("chrome"); Save("setup");
        ShowDialogPane("new"); Save("new");
        HidePane();
        queue.Data.Items.AddRange(new[]{
            new Job { Name = "本地传输测试.zip", Source = "localhost", Total = 10240000, Bytes = 6250000, Speed = 1250111, Connections=4, State = Phase.Active },
            new Job { Name = "中文文件名演示.pdf", Source = "localhost", Chrome = true, Bytes = 802400, State = Phase.Done },
            new Job { Name = "已暂停的任务.bin", Source = "localhost", Total = 8192000, Bytes = 2304888, Resume = true, State = Phase.Paused }
        });
        Refresh(); Tick(); Save("list");
        var sample = new TransferPopup(queue, Reveal);
        var active = queue.Data.Items[0];
        active.Video = true;
        active.Name = "轻舟视频示例 · 海边日落.mp4";
        sample.Preview(active, "progress");
        active.Hls = true;
        active.Total = null;
        active.Segments = 128;
        active.SegmentCount = 210;
        active.Refresh();
        sample.Preview(active, "segments");
        active.Folder = LocalData.DefaultFolder();
        active.State = Phase.Done;
        active.Refresh();
        sample.Preview(active, "complete");
        sample.Preview(new Job { Name = "点播视频.mp4", State = Phase.Failed, Error = "视频需要登录，请检查链接。" }, "failed");
    }
}
