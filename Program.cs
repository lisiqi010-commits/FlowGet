using System.Windows.Threading;
using System.Windows.Media.Imaging;
using System.Diagnostics;

namespace FlowGet;

internal static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length > 0 && args[0].StartsWith("chrome-extension:", StringComparison.OrdinalIgnoreCase))
            return Bridge.NativeHost(args[0]).GetAwaiter().GetResult();
        bool isolated = Path.GetFileName(LocalData.Root).StartsWith("test-", StringComparison.Ordinal);
        if (args.Contains("--register") || args.Contains("--unregister"))
        {
            if (isolated) return 3;
            try
            {
                if (args.Contains("--register")) Bridge.Register(); else Bridge.Unregister();
                return 0;
            }
            catch { return 1; }
        }
        using var single = new Mutex(true, @"Local\" + Bridge.PipeName, out var first);
        if (!first)
        {
            if (args.Contains("--from-chrome")) return 0;
            try
            {
                var type = isolated && args.Contains("--test-exit") ? "test-exit" : "show";
                using var limit = new CancellationTokenSource(3600);
                Bridge.Forward(new Request(type), false, limit.Token).GetAwaiter().GetResult();
                return 0;
            }
            catch { return 2; }
        }
        if (isolated && args.Contains("--test-exit")) return 0;

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        using var lifetime = new CancellationTokenSource();
        try
        {
            var queue = new DownloadQueue();
            if (isolated) queue.Data.Folder = Path.Combine(LocalData.Root, "Downloads");
            var window = new MainWindow(queue, isolated);
            app.MainWindow = window;
            if (isolated && args.Contains("--preview"))
            {
                window.RenderPreview();
                return 0;
            }
            var listener = Bridge.Listen(req => app.Dispatcher.InvokeAsync(async () =>
            {
                if (req.type == "show") { window.Reveal(); return new Reply(true); }
                if (isolated && req.type == "test-exit")
                {
                    _ = app.Dispatcher.InvokeAsync(async () => { await Task.Delay(180); await window.Quit(); });
                    return new Reply(true);
                }
                return await queue.Handoff(req);
            }).Task.Unwrap(), lifetime.Token);
            if (!isolated && !args.Contains("--from-chrome")) window.Show();
            if (!isolated && args.Contains("--from-chrome")) window.BackgroundStart();
            return app.Run();
        }
        catch (Exception ex)
        {
            if (isolated) File.WriteAllText(Path.Combine(LocalData.Root,"error.txt"), ex.ToString());
            else MessageBox.Show("轻舟未能启动，下载记录会保留。\n" + ex.Message, "轻舟下载", MessageBoxButton.OK, MessageBoxImage.Warning);
            return 1;
        }
        finally { lifetime.Cancel(); single.ReleaseMutex(); }
    }
}
