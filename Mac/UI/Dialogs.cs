using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using System.Diagnostics;
using H = Avalonia.Layout.HorizontalAlignment;

namespace FlowGet.Mac;

internal sealed partial class MainWindow
{
    // All task edits are staged in a sheet. Closing it never commits partial changes.
    private sealed class Sheet : Window
    {
        internal readonly StackPanel Fields = Vertical(13);
        internal readonly StackPanel Actions = new()
        {
            Spacing = 8, HorizontalAlignment = H.Right,
            Orientation = Avalonia.Layout.Orientation.Horizontal
        };
        private readonly TextBlock result = Paragraph("");
        internal Action? Submit;

        internal Sheet(string heading, double width = 540)
        {
            Width = width;
            MaxHeight = 630;
            CanResize = false;
            SizeToContent = SizeToContent.Height;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            RequestedThemeVariant = ThemeVariant.Light;
            Background = Brushes.White;
            Title = heading;
            ShowInTaskbar = false;
            result.IsVisible = false;
            var stack = Vertical(18,Text(heading,21,bold:true),Fields,result,Actions);
            stack.Margin = new(25,21);
            Content = new ScrollViewer { Content = stack };
            KeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape) Close();
                else if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.Meta && Submit != null) Submit();
                else return;
                e.Handled = true;
            };
        }

        internal void Report(string text, bool error = true)
        {
            result.Text = text;
            result.Foreground = error ? Warning : Accent;
            result.IsVisible = true;
        }

        internal async void Run(Func<Task> action)
        {
            try { await action(); }
            catch (Exception ex) { Report(ex.Message); }
        }
    }

    private static TextBlock Paragraph(string value)
    {
        var text = Text(value,13,Muted);
        text.TextWrapping = TextWrapping.Wrap;
        text.LineHeight = 21;
        return text;
    }

    private static StackPanel Field(string label, Control input) => Vertical(6, Text(label,13,bold:true), input);

    private void Actions(Sheet sheet, string title, Action save, bool destructive = false)
    {
        void Commit()
        {
            try { save(); sheet.Close(); }
            catch (Exception ex) { sheet.Report(ex.Message); }
        }
        sheet.Submit = Commit;
        sheet.Actions.Children.Add(ActionButton("取消", sheet.Close));
        var ok = ActionButton(title, Commit, true);
        if (destructive) StylePrimary(ok, true);
        sheet.Actions.Children.Add(ok);
    }

    private void Confirm(string title, string body, string verb, Action apply)
    {
        var sheet = new Sheet(title,420);
        sheet.Fields.Children.Add(Paragraph(body));
        Actions(sheet,verb,apply,true);
        _ = sheet.ShowDialog(this);
    }

    private void ClearHistory()
    {
        // A task may finish while the confirmation is open. Leave new results alone.
        var completed = queue.Data.Items.Where(j => j.Completed).ToHashSet();
        Confirm("清除已完成记录？", $"将清除 {completed.Count} 条任务记录，已下载的文件会保留。","清除记录",() =>
        {
            var jobs = queue.Data.Items;
            var original = jobs.ToArray();
            jobs.RemoveAll(j => completed.Contains(j));
            if (!queue.Save())
            {
                jobs.Clear();
                jobs.AddRange(original);
                throw new IOException("清除记录失败，请确认磁盘空间充足后再试。");
            }
            Refresh();
        });
    }

    private void Remove(Job job)
    {
        bool done = job.Completed;
        Confirm(done ? "移除下载记录？" : "移除下载任务？",
            "「" + job.Name + "」" + (done ? "的文件会保留在原目录。" : "的未完成数据将被清理，已下载完成的文件会保留。"),
            done ? "移除记录" : "移除任务", () =>
            {
                if (queue.Data.Items.Contains(job)) queue.Remove(job);
            });
    }

    private async void CopyLink(Job job)
    {
        try
        {
            if (Clipboard == null || !LocalData.IsLink(job.Url)) throw new IOException("此任务没有可复制的下载链接。");
            await Clipboard.SetTextAsync(job.Url);
            Notify("下载链接已复制");
        }
        catch (Exception ex) { Notify(ex.Message); }
    }

    private TextBox FolderPicker(Sheet sheet, string caption)
    {
        var input = new TextBox { Text = queue.Data.Folder, CornerRadius = new(7) };
        var choose = ActionButton("选择目录…", () => sheet.Run(async () =>
        {
            var provider = sheet.StorageProvider;
            if (!provider.CanPickFolder) throw new IOException("无法打开目录选择器，请输入完整的保存路径。");
            string current = input.Text?.Trim() ?? "";
            using var initial = Directory.Exists(current) ? await provider.TryGetFolderFromPathAsync(current) : null;
            var folders = await provider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                AllowMultiple = false, Title = "选择下载目录", SuggestedStartLocation = initial
            });
            using var folder = folders.FirstOrDefault();
            if (folder != null) input.Text = folder.TryGetLocalPath() ?? throw new IOException("请选择本机可访问的目录。");
        }));
        var path = Field(caption,Columns("*,8,Auto",input,new Border(),choose));
        sheet.Fields.Children.Add(path);
        return input;
    }

    private static string EnsureFolder(TextBox input)
    {
        var path = input.Text?.Trim().Trim('"') ?? "";
        if (path.StartsWith("~/",StringComparison.Ordinal))
            path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),path[2..]);
        if (!Path.IsPathFullyQualified(path)) throw new IOException("请输入完整路径或点「选择目录」。");
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(path);
        return path;
    }

    private void NewDownload(string initial = "", bool paste = false)
    {
        var sheet = new Sheet("新建下载",560);
        var links = new TextBox
        {
            Text = initial.Trim(), MaxLength = 500000, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            Height = 117, CornerRadius = new(7), Watermark = "每行一条文件直链、B 站视频页或 M3U8 点播链接"
        };
        var filename = new TextBox { Watermark = "留空时按来源命名", CornerRadius = new(7) };
        string[] Parse() => (links.Text ?? "").Split(['\r','\n'],StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        void TextChanged() => filename.IsEnabled = Parse().Length <= 1;
        links.TextChanged += (_,_) => TextChanged();
        TextChanged();
        sheet.Fields.Children.Add(Field("下载链接",links));
        sheet.Fields.Children.Add(Field("另存为（单条链接可选）",filename));
        var folderInput = FolderPicker(sheet,"保存位置");
        sheet.Fields.Children.Add(Paragraph("遇到同名文件自动编号。按 ⌘ + 回车开始下载。"));
        Actions(sheet,"开始下载",() =>
        {
            var urls = Parse();
            if (urls.Length is 0 or > 200) throw new IOException("请粘贴 1 到 200 条链接，每行一条。");
            int invalid = Array.FindIndex(urls, link => !LocalData.IsLink(link));
            if (invalid >= 0) throw new IOException($"第 {invalid + 1} 条链接无效，请使用 HTTP 或 HTTPS 链接。");
            var folderPath = EnsureFolder(folderInput);
            string title = urls.Length == 1 ? filename.Text?.Trim() ?? "" : "";
            int added = queue.Add(urls,folderPath,title);
            if (added == 0) throw new IOException("未添加任务。请检查链接是否重复，以及是否可以保存记录。");
            ResetFilter();
            Notify(added == urls.Length ? $"已添加 {added} 个任务" : $"已添加 {added} 个任务，跳过 {urls.Length - added} 条重复链接");
        });
        sheet.Opened += (_,_) =>
        {
            links.Focus();
            if (paste) sheet.Run(async () =>
            {
                if (sheet.Clipboard == null) throw new IOException("请在链接框中粘贴下载地址。");
                var text = await sheet.Clipboard.TryGetTextAsync();
                if (string.IsNullOrWhiteSpace(text) || text.Length > links.MaxLength)
                    throw new IOException("剪贴板为空或内容过长，请粘贴下载地址。");
                if (string.IsNullOrEmpty(links.Text)) links.Text = text.Trim();
            });
        };
        _ = sheet.ShowDialog(this);
    }

    private void Settings()
    {
        var sheet = new Sheet("下载设置");
        var folderInput = FolderPicker(sheet,"默认下载目录");
        var data = queue.Data;
        static ComboBox Selection(IEnumerable<int> items, int value) => new()
        {
            ItemsSource = items.ToArray(), SelectedItem = value, HorizontalAlignment = H.Stretch
        };
        var slots = Selection(Enumerable.Range(1,6),data.Slots);
        var threads = Selection([1,2,4,6,8,12,16],data.Threads);
        sheet.Fields.Children.Add(Columns("*,15,*",Field("同时下载的任务数",slots),
            new Border(),Field("单个文件最大连接数",threads)));
        sheet.Fields.Children.Add(Paragraph("保存目录仅影响新任务，连接数在下次启动下载时生效。\n实际连接数和续传能力取决于来源服务器。"));
        Actions(sheet,"保存设置",() =>
        {
            var old = (data.Folder,data.Slots,data.Threads);
            data.Folder = EnsureFolder(folderInput);
            data.Slots = slots.SelectedItem is int n ? n : data.Slots;
            data.Threads = threads.SelectedItem is int t ? t : data.Threads;
            if (!queue.Save())
            {
                (data.Folder,data.Slots,data.Threads) = old;
                throw new IOException("无法保存设置，请检查本机存储空间。");
            }
            queue.Schedule();
            Notify("下载设置已保存");
        });
        _ = sheet.ShowDialog(this);
    }

    private void Chrome()
    {
        var sheet = new Sheet("Chrome 接管",570);
        var status = Paragraph("");
        var path = new TextBox { IsReadOnly = true, FontSize = 12, CornerRadius = new(7), TextWrapping = TextWrapping.Wrap };
        var setup = ActionButton("连接并复制路径", () => sheet.Run(async () =>
        {
            Bridge.Register();
            if (sheet.Clipboard == null) throw new IOException("请手动复制下方扩展目录。");
            await sheet.Clipboard.SetTextAsync(Bridge.ExtensionPath);
            sheet.Report("已准备好本机连接，扩展路径已复制。",false);
        }));
        var locate = ActionButton("打开扩展目录", () => sheet.Run(() =>
        {
            MacFiles.RevealFolder(Bridge.ExtensionPath);
            return Task.CompletedTask;
        }));
        var disconnect = ActionButton("断开连接", () => sheet.Run(() =>
        {
            Bridge.Unregister();
            sheet.Report("已断开。请在 Chrome 的扩展程序页中停用或移除轻舟。",false);
            return Task.CompletedTask;
        }), plain:true);
        void Update()
        {
            bool registered = Bridge.Registered();
            disconnect.IsVisible = registered;
            setup.Content = registered ? "更新连接并复制路径" : "连接并复制路径";
            locate.IsEnabled = registered;
            path.IsVisible = registered;
            path.Text = registered ? Bridge.ExtensionPath : "";
            status.Foreground = registered && File.Exists(Bridge.Stamp) ? Accent : Muted;
            status.Text = !registered ? "首次使用时，请先连接轻舟，再加载 Chrome 扩展。"
                : File.Exists(Bridge.Stamp) ? "已与 Chrome 通信。点绿色帆船即可选择当前网页的视频。"
                : "本机连接已准备好，请在 Chrome 中加载轻舟。";
        }
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_,_) => Update();
        sheet.Opened += (_,_) => { Update(); timer.Start(); };
        sheet.Closed += (_,_) => { timer.Stop(); UpdateSpeed(); };
        sheet.Fields.Children.Add(status);
        sheet.Fields.Children.Add(Paragraph("1    先将轻舟移到「应用程序」，然后点下方按钮准备连接。"));
        sheet.Fields.Children.Add(Columns("Auto,8,Auto,*,Auto",setup,new Border(),locate,new Border(),disconnect));
        sheet.Fields.Children.Add(path);
        sheet.Fields.Children.Add(Paragraph("2    打开 Chrome 扩展页，开启「开发者模式」，点「加载已解压的扩展程序」。"));
        sheet.Fields.Children.Add(Paragraph("3    按 ⇧⌘G 粘贴路径，回车后选中目录。如果是更新，点原扩展的「重新加载」。"));
        sheet.Fields.Children.Add(Paragraph("扩展不读取 Cookie。默认点击帆船时才扫描当前页。"));
        sheet.Actions.Children.Add(ActionButton("关闭",sheet.Close));
        sheet.Actions.Children.Add(ActionButton("打开 Chrome 扩展页", () => sheet.Run(async () =>
        {
            using var process = Process.Start(new ProcessStartInfo("/usr/bin/open")
            {
                UseShellExecute = false,
                ArgumentList = { "-a", "Google Chrome", "chrome://extensions/" }
            }) ?? throw new IOException("请在 Chrome 地址栏输入 chrome://extensions。");
            await process.WaitForExitAsync();
            if (process.ExitCode != 0) throw new IOException("请在 Chrome 地址栏输入 chrome://extensions。");
        }),true));
        _ = sheet.ShowDialog(this);
    }
}
