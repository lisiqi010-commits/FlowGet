using System.Diagnostics;

namespace FlowGet.Mac;

internal static class MacFiles
{
    internal static void Open(Job job)
    {
        if (!job.Completed || !File.Exists(job.PathName)) throw new IOException("文件已被移走或删除。");
        // Never run untrusted scripts, apps or installers via the notification button.
        switch (Path.GetExtension(job.Name).ToLowerInvariant())
        {
            case ".mp4" or ".webm" or ".mov" or ".mkv" or ".m4v" or ".ogv" or ".avi" or ".flv"
                or ".mp3" or ".m4a" or ".ogg" or ".flac" or ".wav" or ".jpg" or ".jpeg" or ".gif"
                or ".png" or ".webp" or ".bmp" or ".txt" or ".pdf" or ".zip" or ".7z" or ".rar":
                Launch(job.PathName, false);
                break;
            default: Reveal(job); break;
        }
    }

    internal static void RevealFolder(string folder)
    {
        if (!Directory.Exists(folder)) throw new IOException("找不到保存目录。");
        Launch(folder, false);
    }

    internal static void Reveal(Job job)
    {
        if (!job.Completed) { RevealFolder(job.Folder); return; }
        if (!File.Exists(job.PathName)) throw new IOException("文件已被移走或删除。");
        Launch(job.PathName, true);
    }

    static void Launch(string path, bool reveal)
    {
        var info = new ProcessStartInfo("/usr/bin/open") { UseShellExecute = false };
        if (reveal) info.ArgumentList.Add("-R");
        info.ArgumentList.Add(Path.GetFullPath(path));
        using var child = Process.Start(info) ?? throw new IOException("无法打开文件，请在访达中检查。");
    }
}
