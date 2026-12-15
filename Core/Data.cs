using System.ComponentModel;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
#if !FLOWGET_MAC
using Microsoft.Win32;
#endif

namespace FlowGet.Core;

public static class LocalData
{
    // A separate storage root keeps integration runs out of the real queue.
    internal static readonly string Root = Path.Combine(
#if FLOWGET_MAC
        MacStorage.Support, "FlowGet",
#else
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FlowGet",
#endif
        Environment.GetEnvironmentVariable("FLOWGET_TEST_ID") is string s && Guid.TryParseExact(s, "N", out _) ? "test-"+s : "user");
    internal static readonly string StateFile = Path.Combine(Root, "queue.dat");

    public static string DefaultFolder()
    {
#if FLOWGET_MAC
        return Path.Combine(MacStorage.Isolated ? Root : MacStorage.Home, "Downloads");
#else
        var path = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders",
                "{374DE290-123F-4565-9164-39C4925E467B}", null) as string;
        return !string.IsNullOrEmpty(path) && Path.IsPathFullyQualified(path) ? path :
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
#endif
    }

    public static QueueData Read()
    {
#if FLOWGET_MAC
        MacStorage.EnsurePrivateRoot();
        if (!File.Exists(StateFile)) return new();
        var plain = MacStorage.Decrypt(File.ReadAllBytes(StateFile));
#else
        Directory.CreateDirectory(Root);
        if (!File.Exists(StateFile)) return new();
        var plain = ProtectedData.Unprotect(File.ReadAllBytes(StateFile), null, DataProtectionScope.CurrentUser);
#endif
        var data = JsonSerializer.Deserialize<QueueData>(plain) ?? throw new InvalidDataException("无法读取下载记录");
        foreach (var job in data.Items)
        {
            if (job.State is Phase.Active or Phase.Stopping) job.State = Phase.Paused;
            if (job.State == Phase.Queued) job.State = Phase.Paused;
        }
        return data;
    }

    public static void Write(QueueData state)
    {
        byte[] raw = JsonSerializer.SerializeToUtf8Bytes(new QueueData
        {
            Folder = state.Folder, Slots = state.Slots, Threads = state.Threads,
            Items = state.Items.Where(j => j.Accepted).ToList()
        });
#if FLOWGET_MAC
        MacStorage.EnsurePrivateRoot();
        MacStorage.WriteAtomic(StateFile, MacStorage.Encrypt(raw));
#else
        var encrypted = ProtectedData.Protect(raw, null, DataProtectionScope.CurrentUser);
        using (var stream = File.Create(StateFile + ".tmp"))
        {
            stream.Write(encrypted);
            stream.Flush(true);
        }
        File.Move(StateFile + ".tmp", StateFile, true);
#endif
    }

    public static bool IsLink(string? url) =>
        url is { Length: > 0 and <= 24576 } && !url.Any(char.IsControl)
        && Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme is "http" or "https")
        && uri.Host.Length != 0 && uri.UserInfo.Length == 0;

    public static string UrlName(string url)
    {
        var uri = new Uri(url);
        var stem = Uri.UnescapeDataString(uri.Segments.LastOrDefault() ?? "");
        return stem is "" or "/" ? uri.Host : Filename(stem);
    }

    public static string Filename(string? input)
    {
        var name = (input ?? "").Replace('\\', '/').Split('/').Last();
        name = new string(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) || char.IsControl(c)
            || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format ? '_' : c).ToArray()).Trim().TrimEnd('.', ' ');
        if (name is "" or "." or "..") return "download.bin";
#if FLOWGET_MAC
        return MacStorage.Filename(name);
#else
        if (Regex.IsMatch(name, @"^(CON|AUX|PRN|NUL|CONIN\$|CONOUT\$|COM[0-9¹²³]|LPT[0-9¹²³]) *(?:\.|$)", RegexOptions.IgnoreCase))
            name = "_" + name;
        if (name.Length > 180)
        {
            var ext = Path.GetExtension(name);
            name = name[..(char.IsHighSurrogate(name[149]) ? 149 : 150)] + (ext.Length <= 28 ? ext : "");
        }
        if (Regex.IsMatch(name, @"\.(lnk|url|scf|website|search-ms|library-ms|local|settingcontent-ms)$|^desktop\.ini$", RegexOptions.IgnoreCase))
            name += ".download";
        return name.TrimEnd('.', ' ');
#endif
    }

    public static string Finish(Job job, TransferResult result)
    {
        string name = Filename(job.Suggested.Length > 0 ? job.Suggested : result.SuggestedName);
        if (new FileInfo(job.Part).Length != result.Bytes) throw new IOException("临时文件长度异常，请重试");
        // Mark Internet downloads before they become visible under their final name.
#if FLOWGET_MAC
        MacStorage.Quarantine(job.Part);
#else
        try { File.WriteAllText(job.Part + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n"); }
        catch (IOException) when (!SupportsStreams(job.Folder)) { }
#endif
        for (int i = 0; i < 10000; i++)
        {
            var candidate = i == 0 ? name : $"{Path.GetFileNameWithoutExtension(name)} ({i}){Path.GetExtension(name)}";
            var target = Path.Combine(job.Folder, candidate);
            try { File.Move(job.Part, target); return candidate; }
            catch (IOException) when (File.Exists(target) || Directory.Exists(target)) { }
        }
        throw new IOException("文件重名过多，请更换下载目录");
    }

#if !FLOWGET_MAC
    static bool SupportsStreams(string path)
    {
        try { return new DriveInfo(Path.GetPathRoot(path)!).DriveFormat is "NTFS" or "ReFS"; }
        catch { return true; }
    }
#endif
}

public class QueueData
{
    public string Folder { get; set; } = LocalData.DefaultFolder();
    public int Slots { get; set; } = 3;
    public int Threads { get; set; } = 4;
    public List<Job> Items { get; set; } = new();
}

public enum Phase { Queued, Active, Stopping, Paused, Done, Failed }

public sealed class Job : INotifyPropertyChanged
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Url { get; set; } = "";
    public string Folder { get; set; } = "";
    public string Name { get; set; } = "";
    public string Suggested { get; set; } = "";
    public string Source { get; set; } = "";
    public string Error { get; set; } = "";
    public bool Chrome { get; set; }
    public bool Video { get; set; }
    public bool Hls { get; set; }
    public bool Bilibili { get; set; }
    public int VideoHeight { get; set; }
    [JsonIgnore] public bool Combining { get; set; }
    [JsonIgnore] public int Segments { get; set; }
    [JsonIgnore] public int SegmentCount { get; set; }
    public Phase State { get; set; }
    public long Bytes { get; set; }
    public long? Total { get; set; }
    public bool Resume { get; set; }
    public DateTime Added { get; set; } = DateTime.Now;
    [JsonIgnore] public bool Accepted { get; set; } = true;
    [JsonIgnore] public string Part => Path.Combine(Folder, ".flowget-" + Id.ToString("N") + ".part");
    [JsonIgnore] public string PathName => Path.Combine(Folder, Name);
    [JsonIgnore] public CancellationTokenSource? Stop { get; set; }
    [JsonIgnore] public TaskCompletionSource<bool>? Receipt { get; set; }
    [JsonIgnore] public DateTimeOffset Deadline { get; set; }
    [JsonIgnore] public long Expected { get; set; }
    [JsonIgnore] public double Speed { get; set; }
    [JsonIgnore] public int Connections { get; set; }
    [JsonIgnore] public bool Removing { get; set; }
    [JsonIgnore] public double Percent => State == Phase.Done ? 100 :
        Hls && SegmentCount > 0 ? Math.Clamp(100d * Segments / SegmentCount, 0, 99) :
        Total > 0 ? Math.Clamp(100d*Bytes/Total.Value,0,100) : 0;
    [JsonIgnore] public bool Busy => State == Phase.Active && (Total == null && SegmentCount == 0 || Merging);
    [JsonIgnore] public bool Merging => State == Phase.Active && (Combining || Hls && SegmentCount > 0 && Segments >= SegmentCount);
    [JsonIgnore] public bool Failed => State == Phase.Failed;
    [JsonIgnore] public bool Completed => State == Phase.Done;
    [JsonIgnore] public bool CanPause => State is Phase.Active or Phase.Queued;
    [JsonIgnore] public string Primary => State switch
    {
        Phase.Active or Phase.Queued => "暂停", Phase.Stopping => "暂停中", Phase.Done => "定位文件",
        Phase.Failed => "重试", _ => "继续"
    };
    [JsonIgnore] public string Label => !Accepted ? "正在接管" : State switch
    {
        Phase.Queued => "等待中", Phase.Stopping => "暂停中", Phase.Paused => "已暂停",
        Phase.Failed => "下载失败", Phase.Done => "已完成",
        _ when Merging => "合并中",
        _ when Bilibili && Bytes == 0 => "读取中",
        _ when Hls && SegmentCount > 0 => $"{Percent:0.#}%",
        _ when Hls => "读取列表",
        _ => Bytes == 0 ? "连接中" : Total > 0 ? $"{Percent:0.#}%" : "下载中"
    };
    [JsonIgnore] public string Detail
    {
        get
        {
            var info = (Bilibili ? (VideoHeight > 0 ? $"B 站 {VideoHeight}p  ·  " : "B 站  ·  ") :
                Hls ? "HLS  ·  " : Video ? "网页视频  ·  " : Chrome ? "Chrome  ·  " : "") + Source;
            if (State == Phase.Done) return $"{Size(Bytes)}    ·    {info}    ·    {Added:MM/dd HH:mm}";
            if (State == Phase.Failed) return Error;
            if (Bilibili && State == Phase.Active)
            {
                if (Combining) return $"正在合并画面和声音    ·    {Size(Bytes)}";
                if (Bytes == 0) return VideoHeight > 0 ? $"已选择 {VideoHeight}p 画面和音轨" : "正在检查分 P 和公开画质";
            }
            if (Hls && State == Phase.Active && SegmentCount > 0)
                return Merging ? $"正在合并为 MP4    ·    {Size(Bytes)}" :
                    $"{Segments} / {SegmentCount} 片段    ·    {Size(Bytes)}" + (Speed > 0 ? $"    ·    {Size(Speed)}/s" : "");
            var size = Total.HasValue ? $"{Size(Bytes)} / {Size(Total.Value)}" : Size(Bytes);
            if (State == Phase.Active && Speed > 0)
            {
                var eta = Total > Bytes ? "    ·    剩余 " + TimeLeft((Total.Value - Bytes)/Speed) : "";
                return $"{size}    ·    {Size(Speed)}/s{eta}    ·    {Connections} 连接";
            }
            if (State == Phase.Paused && Bytes > 0) return size + (Resume ? "    ·    可续传" : "    ·    继续时将从头下载");
            return $"{size}    ·    {info}";
        }
    }
    [JsonIgnore] public string MiniTitle => State switch
    {
        Phase.Done => "下载完成",
        Phase.Active when Merging => "正在合并视频",
        Phase.Active when Bilibili => VideoHeight > 0 ? $"B 站下载 · {VideoHeight}p" : "正在读取 B 站视频",
        Phase.Active => Video ? "正在下载视频" : "正在下载",
        _ => Label
    };
    [JsonIgnore] public string MiniDetail
    {
        get
        {
            if (Completed) return $"{Size(Bytes)}   ·   {Folder}";
            if (Hls || Merging || State != Phase.Active || Speed <= 0) return Detail;
            string size = Total.HasValue ? $"{Size(Bytes)} / {Size(Total.Value)}" : Size(Bytes);
            var remaining = Total > Bytes ? "   ·   剩余 " + TimeLeft((Total.Value - Bytes)/Speed) : "";
            return $"{size}   ·   {Size(Speed)}/s{remaining}";
        }
    }
    [JsonIgnore] public string CloseAction => Completed || Failed ? "关闭" : "隐藏进度，完成后仍会提示";
    [JsonIgnore] public string Info => $"{Name}\n{Source}\n{Folder}" + (Error.Length == 0 ? "" : "\n" + Error);
    public event PropertyChangedEventHandler? PropertyChanged;
    public void Refresh() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    public static string Size(double n)
    {
        var units = new[] { "B","KB","MB","GB","TB","PB" };
        int unit=0;
        while (n >= 1024 && unit < units.Length-1) { n /= 1024; unit++; }
        return $"{n:0.##} {units[unit]}";
    }
    static string TimeLeft(double n) => n >= 3600 ? $"{(int)(n/3600)} 小时 {(int)(n/60)%60} 分"
        : n >= 60 ? $"{(int)n/60} 分 {(int)n%60} 秒" : $"{(int)Math.Ceiling(n)} 秒";

    public void CleanParts()
    {
        foreach (var suffix in new[] { "", ".json", ".json.tmp", ".video", ".audio", ".mux",
            ".video.json", ".video.json.tmp", ".audio.json", ".audio.json.tmp" })
            File.Delete(Part + suffix);
    }
}
