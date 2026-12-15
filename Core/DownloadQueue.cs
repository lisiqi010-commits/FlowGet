#if FLOWGET_MAC
using Avalonia.Threading;
#else
using System.Windows.Threading;
#endif

namespace FlowGet.Core;

// Only the UI dispatcher mutates queue state. The network workers return immutable snapshots.
internal sealed class DownloadQueue
{
#if FLOWGET_MAC
    private readonly Dispatcher ui = Dispatcher.UIThread;
#else
    private readonly Dispatcher ui = Dispatcher.CurrentDispatcher;
#endif
    internal readonly QueueData Data = LocalData.Read();
    internal event Action? Changed;
    internal event Action<string>? Notice;
    internal event Action<Job>? Present;
    internal bool Closing;
    internal int ActiveCount => Data.Items.Count(j => j.Stop != null);
    internal bool HasWork => Data.Items.Any(j => j.Stop != null || j.State == Phase.Queued);
    private readonly HashSet<Task> running = new();

    internal DownloadQueue()
    {
        // Older builds treated video pages as ordinary files. Only reclassify
        // unfinished records. No network traffic until the user resumes a task.
        foreach (var job in Data.Items)
        {
            if (job.Completed || job.Bilibili || !BiliTransfer.IsPage(job.Url)) continue;
            var page = Create(job.Url, job.Folder, job.Suggested, job.Chrome);
            job.Url = page.Url;
            job.Source = page.Source;
            job.Suggested = page.Suggested;
            job.Name = job.Suggested.Length > 0 ? job.Suggested : page.Name;
            job.Video = job.Bilibili = true;
            job.Resume = job.Hls = false;
            job.Bytes = 0;
            job.Total = null;
        }
    }

    internal bool Save()
    {
        try { LocalData.Write(Data); return true; }
        catch (Exception ex) { Notice?.Invoke("无法保存队列，" + ex.Message); return false; }
    }

    internal int Add(IEnumerable<string> urls, string folder, string filename = "", bool chrome = false, bool video = false, bool hls = false)
    {
        if (Closing) return 0;
        var added = new List<Job>();
        foreach (var url in urls.Distinct(StringComparer.Ordinal))
        {
            if (!LocalData.IsLink(url)) continue;
            var job = Create(url, folder, filename, chrome, video, hls);
            if (Duplicate(job.Url)) continue;
            Data.Items.Insert(0, job);
            added.Add(job);
        }
        if (added.Count == 0) return 0;
        if (!Save()) { foreach (var job in added) Data.Items.Remove(job); return 0; }
        Pump();
        if (chrome && added[0].State == Phase.Queued) Present?.Invoke(added[0]);
        return added.Count;
    }

    private bool Duplicate(string url) => Data.Items.Any(j => j.Url == url && j.State is not (Phase.Done or Phase.Failed));
    private static Job Create(string url, string folder, string filename, bool chrome, bool video = false, bool hls = false)
    {
        var uri = new Uri(url);
        var suggested = string.IsNullOrWhiteSpace(filename) ? "" : LocalData.Filename(filename);
        if (BiliTransfer.IsPage(url))
        {
            var page = BiliTransfer.ParsePage(url);
            // Use the server's current part title for browser downloads. Keep explicit desktop renames.
            var custom = !chrome && suggested.Length > 0 ? LocalData.Filename(Path.ChangeExtension(suggested,".mp4")) : "";
            return new Job
            {
                Url = page.Url, Folder = folder, Chrome = chrome, Video = true, Bilibili = true, Source = "www.bilibili.com",
                Suggested = custom, Name = custom.Length > 0 ? custom : suggested.Length == 0 ? $"{page.Id} · P{page.Part}.mp4" : suggested
            };
        }
        hls |= uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);
        if (video || hls)
        {
            string raw = string.IsNullOrWhiteSpace(filename) ? LocalData.UrlName(url) : suggested;
            string ext = Path.GetExtension(raw).ToLowerInvariant();
            if (hls || ext is not (".mp4" or ".webm" or ".mov" or ".m4v" or ".mkv" or ".ogv" or ".avi" or ".flv"))
                ext = ".mp4";
            string stem = Path.GetFileNameWithoutExtension(raw);
            suggested = LocalData.Filename((string.IsNullOrWhiteSpace(stem) ? "网页视频" : stem) + ext);
        }
        return new Job { Url = url, Folder = folder, Chrome = chrome, Source = uri.Host, Video = video || hls, Hls = hls,
            Suggested = suggested, Name = suggested.Length == 0 ? LocalData.UrlName(url) : suggested };
    }

    internal async Task<Reply> Handoff(Request req)
    {
        if (Closing || req.type != "download" || !LocalData.IsLink(req.url))
            return new(false, "链接不可用");
        bool bili = BiliTransfer.IsPage(req.url!);
        if (Duplicate(bili ? BiliTransfer.ParsePage(req.url!).Url : req.url!)) return new(false, "轻舟里已有该任务");
        var now = DateTimeOffset.UtcNow;
        if (req.expiresAt > 0 && req.expiresAt < now.ToUnixTimeMilliseconds() + 300)
            return new(false, "请求已超时");
        if (!req.automatic)
            return Add(new[] { req.url! }, Data.Folder, req.filename ?? "", true, req.video, req.hls) == 1
                ? new(true) : new(false, "添加下载失败");
        // A browser download of the playlist itself must not be cancelled for a remux.
        if (bili || req.hls || req.video || new Uri(req.url!).AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
            return new(false, "请从视频列表选择点播视频");
        if (ActiveCount >= Data.Slots) return new(false, "下载队列已满，本次由 Chrome 继续");
        var job = Create(req.url!, Data.Folder, req.filename ?? "", true);
        job.Expected = req.size;
        job.Accepted = false;
        job.Receipt = new(TaskCreationOptions.RunContinuationsAsynchronously);
        job.Deadline = now.AddSeconds(10);
        if (req.expiresAt > 0 && req.expiresAt < job.Deadline.ToUnixTimeMilliseconds())
            job.Deadline = DateTimeOffset.FromUnixTimeMilliseconds(req.expiresAt);
        Data.Items.Insert(0, job);
        Pump();
        return await job.Receipt.Task ? new(true) : new(false, "无法确认文件，本次由 Chrome 继续");
    }

    internal void Schedule() => Pump();

    // Some media URLs return a successful status with an error document.
    private static string CheckVideo(string path)
    {
        using var file = File.OpenRead(path);
        var prefix = new byte[16];
        if (file.Read(prefix) < prefix.Length) throw new IOException("没有收到可播放的视频，请刷新网页后重试。");
        string format = System.Text.Encoding.ASCII.GetString(prefix, 4, 4);
        var ext = format is "ftyp" or "moov" or "mdat" or "free" or "wide" ? ".mp4" :
            prefix[0] == 0x1A && prefix[1] == 0x45 && prefix[2] == 0xDF && prefix[3] == 0xA3 ? ".webm" : null;
        if (ext == null) throw new IOException("未收到 MP4 或 WebM 视频，请在网页中换一个视频来源。");
        return ext;
    }

    private void Pump()
    {
        if (!Closing)
        {
            while (ActiveCount < Data.Slots)
            {
                var job = Data.Items.LastOrDefault(j => j.State == Phase.Queued);
                if (job == null) break;
                job.State = Phase.Active;
                job.Error = "";
                if (job.Hls || job.Bilibili)
                {
                    job.Combining = false;
                    job.VideoHeight = 0;
                    job.Segments = job.SegmentCount = 0;
                    job.Bytes = 0;
                    job.Total = null;
                }
                job.Stop = new();
                if (!job.Accepted)
                    job.Stop.CancelAfter((int)Math.Clamp((job.Deadline - DateTimeOffset.UtcNow).TotalMilliseconds, 1, 10000));
                job.Refresh();
                if (job.Accepted) Present?.Invoke(job);
                var task = Work(job);
                running.Add(task);
                _ = Track(task);
            }
        }
        Changed?.Invoke();
    }

    private async Task Track(Task t)
    {
        try { await t; } finally { running.Remove(t); }
    }

    // A successful response to Chrome lets it cancel its original download.
    // Only acknowledge a writable destination with matching data and a saved task.
    private bool Accept(Job job, long? total, long bytes)
    {
        if (job.Accepted) return true;
        if (job.Stop!.IsCancellationRequested || DateTimeOffset.UtcNow >= job.Deadline ||
            (job.Expected > 0 && total.HasValue && job.Expected != total))
        {
            job.Stop.Cancel();
            return false;
        }
        if (bytes == 0 || (job.Expected > 0 && total == null)) return false;
        job.Accepted = true;
        job.Stop.CancelAfter(Timeout.Infinite);
        if (!Save() || DateTimeOffset.UtcNow >= job.Deadline)
        {
            job.Accepted = false;
            job.Stop.Cancel();
            return false;
        }
        job.Receipt!.TrySetResult(true);
        Present?.Invoke(job);
        return true;
    }

    private async Task Work(Job job)
    {
        var stop = job.Stop!;
        var token = stop.Token;
        long timestamp = Environment.TickCount64;
        long previous = job.Bytes;
        void OnProgress(TransferProgress progress)
        {
            ui.InvokeAsync(() =>
            {
                if (job.Stop != stop || token.IsCancellationRequested) return;
                job.Bytes = progress.Bytes;
                job.Total = progress.Total;
                job.Connections = progress.Connections;
                job.Resume = progress.Resumable;
                Accept(job, job.Total, job.Bytes);
                var elapsed = Environment.TickCount64 - timestamp;
                if (elapsed >= 350 || job.Bytes < previous)
                {
                    var speed = Math.Max(0, job.Bytes - previous)*1000d/Math.Max(1,elapsed);
                    job.Speed = job.Speed == 0 ? speed : 0.65*speed + 0.35*job.Speed;
                    previous = job.Bytes;
                    timestamp += elapsed;
                }
                job.Refresh();
            });
        }

        var request = new TransferRequest(job.Url, job.Part, Data.Threads);
        void OnBili(string title, int height, bool merging)
        {
            ui.InvokeAsync(() =>
            {
                if (job.Stop != stop || token.IsCancellationRequested) return;
                if (job.Suggested.Length == 0)
                    job.Name = LocalData.Filename(title.Replace('/','_').Replace('\\','_')+".mp4");
                job.VideoHeight = height;
                job.Combining = merging;
                job.Refresh();
            });
        }
        void OnSegment(int done, int total)
        {
            ui.InvokeAsync(() =>
            {
                if (job.Stop != stop || token.IsCancellationRequested) return;
                job.Segments = done;
                job.SegmentCount = total;
                job.Refresh();
            });
        }
        try
        {
            string? detectedExtension = null;
            var result = await Task.Run(async () =>
            {
                Directory.CreateDirectory(job.Folder);
                if (job.Bilibili) return await BiliTransfer.RunAsync(request, OnProgress, token, OnBili);
                if (job.Hls) return await HlsTransfer.RunAsync(request, OnProgress, token, OnSegment);
                var file = await HttpTransfer.RunAsync(request, OnProgress, token);
                if (job.Video)
                {
                    try
                    {
                        detectedExtension = CheckVideo(job.Part);
                        if (detectedExtension == ".mp4")
                            DashMux.VerifyClearVideo(job.Part, token);
                    }
                    catch (IOException) { job.CleanParts(); throw; }
                }
                return file;
            }, token);
            token.ThrowIfCancellationRequested();
            if (detectedExtension != null) job.Suggested = Path.ChangeExtension(job.Suggested, detectedExtension);
            job.Bytes = result.Bytes;
            job.Total = result.Bytes;
            if (!Accept(job, job.Total, job.Bytes)) throw new IOException("Chrome 已继续下载");
            if (job.Expected > 0 && job.Expected != result.Bytes) throw new IOException("收到的文件大小与 Chrome 不一致");
            job.Name = LocalData.Finish(job, result);
            job.State = Phase.Done;
            job.Url = "";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { job.State = Phase.Paused; }
        catch (Exception e)
        {
            job.Error = e.Message;
            job.State = token.IsCancellationRequested ? Phase.Paused : Phase.Failed;
        }
        finally
        {
            job.Receipt?.TrySetResult(false);
            job.Speed = 0;
            job.Stop = null;
            stop.Dispose();
            if (!job.Accepted || job.Removing || job.Completed)
            {
                try { job.CleanParts(); }
                catch (Exception ex) { Notice?.Invoke("清理临时文件失败，" + ex.Message); }
                if (!job.Accepted || job.Removing) Data.Items.Remove(job);
            }
            job.Refresh();
            Save();
            if (!Closing && job.Accepted && !job.Removing && (job.Completed || job.Failed))
                Present?.Invoke(job);
            Pump();
        }
    }

    internal void Pause(Job j)
    {
        if (j.State == Phase.Active) { j.State = Phase.Stopping; j.Stop!.Cancel(); }
        else if (j.State == Phase.Queued) j.State = Phase.Paused;
        j.Refresh();
    }

    internal void Change(Job? selected, bool pause)
    {
        foreach (var job in Data.Items.Where(j => selected == null || j == selected))
        {
            if (pause) Pause(job);
            else if (job.State == Phase.Paused || (selected != null && job.Failed))
            {
                job.State = Phase.Queued;
                job.Refresh();
            }
        }
        Save();
        Pump();
    }

    internal void Remove(Job job)
    {
        if (job.Stop != null)
        {
            job.Removing = true;
            Pause(job);
        }
        else
        {
            try { if (!job.Completed) job.CleanParts(); }
            catch (Exception ex) { Notice?.Invoke("清理临时文件失败，" + ex.Message); return; }
            Data.Items.Remove(job);
        }
        Save();
        Pump();
    }

    internal async Task Shutdown()
    {
        Closing = true;
        Change(null, true);
        await Task.WhenAll(running.ToArray());
        Save();
    }
}
