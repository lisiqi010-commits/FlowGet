using System.Windows.Threading;

namespace FlowGet;

// Exercise the same panel and queue in an isolated test application without desktop input.
public partial class TransferPopup
{
    [STAThread]
    public static int Main()
    {
        Environment.SetEnvironmentVariable("FLOWGET_TEST_ID",Guid.NewGuid().ToString("N"));
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        try
        {
            var old = new QueueData();
            Directory.CreateDirectory(LocalData.Root);
            old.Items.Add(new Job { State = Phase.Failed, Url = "https://m.bilibili.com/video/av123/?p=2&spm=example", Suggested = "自选名字.zip" });
            old.Items.Add(new Job { State = Phase.Done, Name = "old.bin" });
            LocalData.Write(old);
            var queue = new DownloadQueue();
            var migrated = queue.Data.Items[0];
            if (!migrated.Bilibili || !migrated.Video || migrated.Hls || !migrated.Failed ||
                migrated.Suggested != "自选名字.mp4" || migrated.Url != "https://www.bilibili.com/video/av123/?p=2" ||
                queue.Data.Items[1].Name != "old.bin" || queue.HasWork) throw new Exception("Legacy queue migration");
            Console.WriteLine("PASS old Bili task migration without auto-start");
            queue.Data.Items.Clear();
            File.Delete(LocalData.StateFile);
            var window = new TransferPopup(queue, () => throw new Exception("Unexpected activation"))
                { Opacity = 0, IsHitTestVisible = false };
            window.Exercise();
            window.Stop();
            app.Shutdown();
            return 0;
        }
        finally
        {
            if (Path.GetFileName(LocalData.Root).StartsWith("test-") && Directory.Exists(LocalData.Root)
                && !Directory.EnumerateFileSystemEntries(LocalData.Root).Any()) Directory.Delete(LocalData.Root);
        }
    }

    private void Exercise()
    {
        void Check(bool good,string text)
        {
            if (!good) throw new Exception("FAIL " + text);
            Console.WriteLine("PASS " + text);
        }
        void Layout() { UpdateLayout(); Dispatcher.Invoke(()=>{},DispatcherPriority.ApplicationIdle); }
        using var running = new CancellationTokenSource();
        var a = new Job { Name="sample.mp4", State=Phase.Active, Stop=running, Video=true, Total=200, Bytes=40, Speed=1024 };
        var b = new Job { Name="other.webm", State=Phase.Active, Video=true };
        queue.Data.Items.AddRange(new[]{a,b});
        Present(a);
        Layout();
        Check(IsVisible && Topmost && !ShowActivated && !IsActive && !ShowInTaskbar, "non-activating progress window");
        Check(SystemParameters.WorkArea.Contains(new Rect(Left,Top,ActualWidth,ActualHeight)),"inside desktop work area");
        Check(Downloading.IsVisible && !Actions.IsVisible && a.Percent == 20, "progress");
        HideCurrent();
        Check(!IsVisible && a.State == Phase.Active && queue.HasWork && !running.IsCancellationRequested, "dismiss progress keeps transfer live");
        a.Stop = null;
        a.State = Phase.Done;
        a.Bytes = 200;
        a.Refresh();
        Present(a);
        Layout();
        Check(IsVisible && Actions.IsVisible && !Downloading.IsVisible &&
            Actions.Children.OfType<Button>().All(c=>c.IsVisible && c.IsEnabled) && Actions.Children.Count == 3,
            "completed job reappears with three actions");
        Present(b);
        Layout();
        Check(Current == a && Pager.IsVisible, "new job does not replace an unanswered completion");
        Step(1);
        Check(Current == b,"pager");
        b.State = Phase.Failed;
        b.Refresh();
        Present(b);
        Layout();
        Check(Failure.IsVisible && !Actions.IsVisible, "failure actions");
        HideCurrent();
        Check(Current == a && IsVisible, "pending completion retained");
        HideCurrent();
        Check(!IsVisible && cards.Count==0 && a.Completed && queue.Data.Items.Contains(a),
            "dismiss completion retains record and leaves no window");
        Check(!queue.HasWork && !IsVisible, "hidden app eligible for idle exit");
    }
}
