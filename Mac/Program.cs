using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;

namespace FlowGet.Mac;

internal static class Program
{
    internal static bool Background, UiTest;
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length > 0 && args[0].StartsWith("chrome-extension:", StringComparison.OrdinalIgnoreCase))
            return Bridge.NativeHost(args[0]).GetAwaiter().GetResult();
        UiTest = args.Contains("--ui-test");
        bool test = UiTest || args.Contains("--self-test");
        if (test && !Guid.TryParseExact(Environment.GetEnvironmentVariable("FLOWGET_TEST_ID"), "N", out _))
            Environment.SetEnvironmentVariable("FLOWGET_TEST_ID", Guid.NewGuid().ToString("N"));
        try
        {
            if (args.Contains("--self-test")) return SelfTest.Run().GetAwaiter().GetResult();
            if (args.Contains("--register")) { Bridge.Register(); return 0; }
            if (args.Contains("--unregister")) { Bridge.Unregister(); return 0; }
            Background = args.Contains("--from-chrome");
            using var instance = Bridge.TryAcquireInstance();
            if (instance == null)
            {
                if (Background) return 0;
                if (test) throw new InvalidOperationException("Unexpected test instance");
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                var result = Bridge.Forward(new Request("show"), false, timeout.Token).GetAwaiter().GetResult();
                return result.ok ? 0 : 2;
            }
            return AppBuilder.Configure<FlowApplication>().UseAvaloniaNative().UseSkia()
                .With(new AvaloniaNativePlatformOptions { RenderingMode = [AvaloniaNativeRenderingMode.Software] })
                .StartWithClassicDesktopLifetime(args, ShutdownMode.OnExplicitShutdown);
        }
        catch (Exception ex)
        {
            if (test) Console.Error.WriteLine(ex);
            else Console.Error.WriteLine("轻舟未能启动，已保留下载记录。" + ex.Message);
            return 1;
        }
    }
}

internal sealed class FlowApplication : Application
{
    readonly CancellationTokenSource lifetime = new();
    DownloadQueue queue = null!;
    MainWindow main = null!;
    ProgressWindow popup = null!;
    IClassicDesktopStyleApplicationLifetime desktop = null!;
    TrayIcon? tray;
    DispatcherTimer? idle;
    bool exiting;
    int idleSeconds;

    public override void Initialize()
    {
        RequestedThemeVariant = ThemeVariant.Light;
        Styles.Add(new FluentTheme());
        Name = "轻舟下载";
    }

    public override void OnFrameworkInitializationCompleted()
    {
        desktop = (IClassicDesktopStyleApplicationLifetime)ApplicationLifetime!;
        queue = new DownloadQueue();
        main = new MainWindow(queue, () => Quit());
        if (!Program.Background) desktop.MainWindow = main;
        popup = new ProgressWindow(queue, main.Reveal);
        main.Closing += (_, e) =>
        {
            if (exiting) return;
            e.Cancel = true;
            main.Hide();
        };
        desktop.ShutdownRequested += (_, e) =>
        {
            if (!exiting) { e.Cancel = true; Quit(); }
        };
        desktop.Exit += (_, _) => { lifetime.Cancel(); tray?.Dispose(); };
        if (!Program.UiTest)
        {
            using var icon = AssetLoader.Open(new Uri("avares://FlowGet/Assets/logo.png"));
            var menu = new NativeMenu();
            var show = new NativeMenuItem("显示轻舟下载");
            show.Click += (_, _) => main.Reveal();
            var quit = new NativeMenuItem("暂停并退出");
            quit.Click += (_, _) => Quit();
            menu.Items.Add(show);
            menu.Items.Add(new NativeMenuItemSeparator());
            menu.Items.Add(quit);
            tray = new TrayIcon { Icon = new WindowIcon(icon), ToolTipText = "轻舟下载", Menu = menu, IsVisible = true };
            tray.Clicked += (_, _) => main.Reveal();
            TrayIcon.SetIcons(this, new TrayIcons { tray });
            idle = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            idle.Tick += (_, _) =>
            {
                if (main.IsVisible || popup.IsVisible || queue.HasWork) idleSeconds = 0;
                else if (++idleSeconds >= 20) Quit();
            };
            idle.Start();
        }
        _ = Listen();
        base.OnFrameworkInitializationCompleted();
        // Explicit shutdown keeps the app alive even when the first request came from Chrome.
        if (Program.UiTest) Dispatcher.UIThread.Post(CheckWindow, DispatcherPriority.Background);
    }

    async Task Listen()
    {
        try
        {
            await Bridge.Listen(req => Dispatcher.UIThread.InvokeAsync(async () =>
            {
                if (req.type == "show") { main.Reveal(); return new Reply(true); }
                return await queue.Handoff(req);
            }), lifetime.Token);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception e)
        {
            Console.Error.WriteLine("Chrome 连接中断。" + e.Message);
            if (Program.UiTest) Quit(1);
        }
    }

    async void CheckWindow()
    {
        try
        {
            await Task.Delay(400);
            if (!main.IsVisible || main.Bounds.Width < 100) throw new Exception("Main window did not render");
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            using var server = new SampleDownload(limit.Token);
            var message = new Request("download",server.Url,"轻舟检测.bin",true,SampleDownload.Body.Length,
                DateTimeOffset.UtcNow.AddSeconds(10).ToUnixTimeMilliseconds());
            var reply = await Task.Run(() => Bridge.Forward(message, false, limit.Token));
            if (!reply.ok) throw new Exception("Automatic handoff failed: " + reply.error);
            while (!queue.Data.Items.Any(j => j.Completed)) await Task.Delay(60, limit.Token);
            await Task.Delay(200);
            var item = queue.Data.Items.First(j => j.Completed);
            if (!popup.IsVisible || !File.ReadAllBytes(item.PathName).SequenceEqual(SampleDownload.Body))
                throw new Exception("Completion notice or file data mismatch");
            Console.WriteLine("PASS macOS main window, native IPC download, progress and completion window");
            Quit();
        }
        catch (Exception e) { Console.Error.WriteLine(e); Quit(1); }
    }

    async void Quit(int code = 0)
    {
        if (exiting) return;
        exiting = true;
        idle?.Stop();
        lifetime.Cancel();
        popup.Stop();
        try { await queue.Shutdown(); }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); code = 1; }
        desktop.Shutdown(code);
    }
}
