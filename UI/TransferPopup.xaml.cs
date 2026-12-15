using System.Diagnostics;
using System.Windows.Media.Imaging;

namespace FlowGet;

internal static class FileActions
{
    public static bool Open(Job job)
    {
        if (!job.Completed || !File.Exists(job.PathName)) throw new IOException("文件已移动或删除，请检查下载目录。");
        string ext = Path.GetExtension(job.Name).ToLowerInvariant();
        if (ext is not (".mp4" or ".webm" or ".mov" or ".mkv" or ".m4v" or ".ogv" or ".avi" or ".flv"
            or ".mp3" or ".m4a" or ".ogg" or ".flac" or ".wav" or ".jpg" or ".jpeg" or ".gif" or ".png"
            or ".webp" or ".bmp" or ".txt" or ".pdf" or ".zip" or ".7z" or ".rar"))
        {
            if (MessageBox.Show($"请确认文件来源可信。使用系统默认程序打开「{job.Name}」？", "轻舟下载",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No, MessageBoxOptions.DefaultDesktopOnly)
                != MessageBoxResult.Yes) return false;
        }
        Process.Start(new ProcessStartInfo(job.PathName) { UseShellExecute = true, Verb = "open" });
        return true;
    }

    public static void Locate(string path, bool select)
    {
        if (select ? !File.Exists(path) : !Directory.Exists(path)) throw new IOException("文件或目录已移动，无法定位。");
        var info = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"));
        info.Arguments = (select ? "/select," : "") + "\"" + path + "\"";
        Process.Start(info);
    }
}

// One compact window collects simultaneous downloads. Closing a live card only hides progress.
public partial class TransferPopup : Window
{
    private readonly DownloadQueue queue;
    private readonly List<Job> cards = new();
    private readonly Action manage;
    private Job? Current => DataContext as Job;
    private bool shuttingDown;

    internal TransferPopup(DownloadQueue queue, Action manage)
    {
        this.queue = queue;
        this.manage = manage;
        InitializeComponent();
        Place();
        queue.Present += Present;
        queue.Changed += Prune;
        Closing += (_,e) =>
        {
            if (shuttingDown) return;
            e.Cancel = true;
            HideCurrent();
        };
    }

    private void Place()
    {
        var bounds = SystemParameters.WorkArea;
        Left = Math.Max(bounds.Left, bounds.Right - Width - 8);
        Top = Math.Max(bounds.Top, bounds.Bottom - Height - 4);
    }

    internal void Stop()
    {
        shuttingDown = true;
        queue.Present -= Present;
        queue.Changed -= Prune;
        cards.Clear();
        Hide();
    }

    private void Present(Job job)
    {
        if (shuttingDown || queue.Closing || !job.Accepted || job.Removing) return;
        bool existing = cards.Contains(job);
        if (!existing) cards.Add(job);
        // Avoid switching a button's target under the pointer.
        bool select = Current == null || Current == job || (!IsMouseOver &&
            (job.Completed || job.Failed || Current is { Completed:false, Failed:false }));
        ShowCard(select ? job : Current);
        if (!IsVisible) { Place(); Show(); }
    }

    private void Prune()
    {
        if (cards.Count == 0) return;
        if (cards.RemoveAll(j => j.Removing || !queue.Data.Items.Contains(j)) == 0) return;
        ShowCard(Current != null && cards.Contains(Current) ? Current : cards.FirstOrDefault());
    }

    private void ShowCard(Job? current)
    {
        DataContext = current;
        Warning.Visibility = Visibility.Collapsed;
        if (current == null) { if (IsVisible) Hide(); return; }
        Pager.Visibility = cards.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        Position.Text = $"{cards.IndexOf(current)+1} / {cards.Count}";
        Downloading.Visibility = !current.Completed && !current.Failed ? Visibility.Visible : Visibility.Collapsed;
        Actions.Visibility = current.Completed ? Visibility.Visible : Visibility.Collapsed;
        Failure.Visibility = current.Failed ? Visibility.Visible : Visibility.Collapsed;
        Status.Foreground = current.Failed ? Brushes.IndianRed : (Brush)FindResource("Accent");
        Title = "轻舟下载 · " + current.MiniTitle;
    }

    private void Step(int delta)
    {
        if (Current == null || cards.Count == 0) return;
        ShowCard(cards[(cards.IndexOf(Current)+delta+cards.Count)%cards.Count]);
    }
    private void Previous(object sender, RoutedEventArgs e) => Step(-1);
    private void Next(object sender, RoutedEventArgs e) => Step(1);
    private void HideCurrent()
    {
        if (Current == null) return;
        int index = cards.IndexOf(Current);
        cards.Remove(Current);
        ShowCard(cards.Count == 0 ? null : cards[Math.Clamp(index, 0, cards.Count - 1)]);
    }
    private void Dismiss(object sender, RoutedEventArgs e) => HideCurrent();
    private void Change(object sender, RoutedEventArgs e)
    {
        var job = Current;
        if (job == null || job.Completed || job.State == Phase.Stopping) return;
        queue.Change(job, job.CanPause);
        if (job == Current) ShowCard(job);
    }
    private void Manage(object sender, RoutedEventArgs e) { HideCurrent(); manage(); }

    private void Act(Func<Job,bool> action)
    {
        var job = Current;
        if (job?.Completed != true) return;
        try
        {
            if (action(job) && Current == job) HideCurrent();
        }
        catch (Exception ex)
        {
            Warning.Visibility = Visibility.Visible;
            Problem.Text = ex.Message;
            Problem.ToolTip = ex.Message;
        }
    }

    private void Open(object sender, RoutedEventArgs e) => Act(FileActions.Open);
    private void Folder(object sender, RoutedEventArgs e) => Act(j => { FileActions.Locate(j.PathName, true); return true; });

    internal void Preview(Job job, string name)
    {
        if (!cards.Contains(job)) cards.Add(job);
        ShowCard(job);
        Panel.Measure(new Size(Width,Height));
        Panel.Arrange(new Rect(0,0,Width,Height));
        Panel.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)Width,(int)Height,96,96,PixelFormats.Pbgra32);
        bitmap.Render(Panel);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(LocalData.Root, name+".png"));
        encoder.Save(file);
    }
}
