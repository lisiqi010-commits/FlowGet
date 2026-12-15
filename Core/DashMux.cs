using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FlowGet.Core;

public static class DashMux
{
    internal static void VerifyClearVideo(string path, CancellationToken token)
    {
        using var input = File.OpenRead(LocalPath(path));
        Inspect(input, true, false, token);
    }

    public static async Task RunAsync(string videoPath, string? audioPath, string outputPath, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var output = LocalPath(outputPath);
        if (File.Exists(output)) throw new IOException("合并目标已存在，请更换文件名。");
#if FLOWGET_MAC
        var exe = MacStorage.FFmpeg();
#else
        var exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "WinGet", "Links", "ffmpeg.exe");
        if (!Path.IsPathFullyQualified(exe) || !File.Exists(exe))
            throw new IOException("合并视频需要 FFmpeg，请通过 WinGet 安装 Gyan.FFmpeg。");
#endif

        // Hold read-only handles until FFmpeg exits. No writes or replacement
        // of an inspected input are allowed during the merge.
        using var video = File.OpenRead(LocalPath(videoPath));
        using var audio = audioPath == null ? null : File.OpenRead(LocalPath(audioPath));
        Inspect(video, true, audio == null, token);
        if (audio != null) Inspect(audio, false, true, token);

        var temp = output + ".mux";
        if (File.Exists(temp)) throw new IOException("合并临时文件已存在，请先清理旧任务。");
        var settings = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(exe)!,
            RedirectStandardError = true
        };
        void Args(params string[] args)
        {
            foreach (var arg in args) settings.ArgumentList.Add(arg);
        }
        void AddInput(FileStream file) => Args("-protocol_whitelist", "file", "-f", "mov",
            "-enable_drefs", "0", "-use_absolute_path", "0", "-i", file.Name);

        Args("-nostdin", "-hide_banner", "-loglevel", "error", "-xerror", "-n");
        AddInput(video);
        if (audio != null) AddInput(audio);
        Args("-map", "0:v:0", "-map", audio == null ? "0:a:0" : "1:a:0",
            "-map_metadata", "-1", "-map_chapters", "-1", "-c", "copy", "-movflags", "+faststart",
            "-f", "mp4", temp);
        token.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(30));
        using var process = Process.Start(settings) ?? throw new IOException("无法启动 FFmpeg。");
        try
        {
            var drain = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
            try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                await process.WaitForExitAsync().ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                throw new IOException("合并视频超时，请稍后重试。");
            }
            await drain.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (process.ExitCode != 0 || !File.Exists(temp))
                throw new IOException("视频合并失败，请检查音视频轨道是否完整且兼容 MP4。");
            using (var merged = File.OpenRead(temp)) Inspect(merged, true, true, token);
            token.ThrowIfCancellationRequested();
            File.Move(temp, output);
        }
        finally { File.Delete(temp); }
    }

    private static string LocalPath(string path)
    {
#if FLOWGET_MAC
        if (!Path.IsPathFullyQualified(path) || path.StartsWith("//", StringComparison.Ordinal))
            throw new IOException("合并仅支持本机文件路径。");
#else
        if (!Path.IsPathFullyQualified(path) || !char.IsLetter(path[0]) || path[1] != ':' ||
            path.IndexOf(':', 2) >= 0 || new DriveInfo(path[..2]).DriveType == DriveType.Network)
            throw new IOException("合并仅支持本机磁盘上的文件。");
#endif
        return Path.GetFullPath(path);
    }

    // Walk the ISO BMFF box headers, not the compressed payload. In particular,
    // looking for the literal string "pssh" inside mdat could reject clear media.
    private static void Inspect(FileStream input, bool requireVideo, bool requireAudio, CancellationToken token)
    {
        bool ftyp = false, moov = false, media = false, video = false, audio = false;
        int count = 0;
        byte[] buffer = new byte[16];
        static IOException Invalid() => new("音视频轨道不是完整的 MP4 文件。");
        static IOException Protected() => new("此媒体包含加密或 DRM 标记，仅支持未加密的公开音视频。");
        void Read(long position, int length, long limit)
        {
            if (position > limit - length) throw Invalid();
            input.Position = position;
            for (int done = 0; done < length;)
            {
                int n = input.Read(buffer, done, length - done);
                if (n == 0) throw Invalid();
                done += n;
            }
        }
        void Boxes(long position, long limit, string parent, int depth)
        {
            if (depth > 16 || position > limit) throw Invalid();
            while (position < limit)
            {
                token.ThrowIfCancellationRequested();
                if (++count > 500000) throw Invalid();
                Read(position, 8, limit);
                long size = BinaryPrimitives.ReadUInt32BigEndian(buffer);
                string type = Encoding.ASCII.GetString(buffer, 4, 4);
                long data = position + 8;
                if (size == 1)
                {
                    Read(data, 8, limit);
                    size = BinaryPrimitives.ReadInt64BigEndian(buffer);
                    data += 8;
                }
                else if (size == 0) size = limit - position;
                if (size < data - position || size > limit - position) throw Invalid();
                long end = position + size;

                switch (type)
                {
                    case "pssh": case "sinf": case "tenc": case "encv": case "enca":
                    case "senc": case "drms": case "drmi": case "iSFM": case "schm":
                        throw Protected();
                    case "sbgp": case "sgpd":
                        Read(data, 8, end);
                        if (Encoding.ASCII.GetString(buffer, 4, 4) == "seig") throw Protected();
                        break;
                    case "uuid":
                        Read(data, 16, end);
                        if (Convert.ToHexString(buffer) is "A2394F525A9B4F14A2446C427C648DF4"
                            or "8974DBCE7BE74C5184F97148F9882554" or "D08A4F1810F34A82B6C832D8ABA183D3")
                            throw Protected();
                        break;
                    case "ftyp": ftyp |= depth == 0 && end - data >= 8; break;
                    case "mdat": media |= depth == 0 && end > data; break;
                    case "moov": case "trak": case "mdia": case "minf": case "stbl":
                    case "moof": case "traf": case "mvex": case "dinf": case "schi": case "wave":
                        if (type == "moov" && depth == 0) moov = true;
                        Boxes(data, end, type, depth + 1);
                        break;
                    case "hdlr" when parent == "mdia":
                        Read(data, 12, end);
                        string handler = Encoding.ASCII.GetString(buffer, 8, 4);
                        video |= handler == "vide";
                        audio |= handler == "soun";
                        break;
                    case "stsd": case "dref":
                        // FullBox flags and entry_count precede the nested entries.
                        Boxes(data + 8, end, type, depth + 1);
                        break;
                    case "url " when parent == "dref":
                        Read(data, 4, end);
                        if ((buffer[3] & 1) == 0) throw new IOException("不支持引用外部文件的视频轨道。");
                        break;
                    case "avc1": case "avc3": case "hev1": case "hvc1": case "av01":
                    case "vp09": case "mp4v": case "dvhe": case "dvh1":
                        if (parent == "stsd") Boxes(data + 78, end, type, depth + 1);
                        break;
                    case "mp4a": case "ac-3": case "ec-3": case "Opus": case "fLaC": case "alac":
                        if (parent == "stsd")
                        {
                            Read(data, 10, end);
                            int header = BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(8)) switch
                            {
                                0 => 28, 1 => 44, 2 => 64, _ => throw Invalid()
                            };
                            Boxes(data + header, end, type, depth + 1);
                        }
                        break;
                    default:
                        if (parent == "dref") throw new IOException("不支持外部媒体引用。");
                        if (parent == "stsd") throw new IOException("不支持此音视频轨道格式。");
                        break;
                }
                position = end;
            }
        }
        Boxes(0, input.Length, "", 0);
        if (!ftyp || !moov || !media) throw Invalid();
        if (requireVideo && !video) throw new IOException("没有找到可用的视频轨道。");
        if (requireAudio && !audio) throw new IOException("没有找到可用的音频轨道。");
    }
}
