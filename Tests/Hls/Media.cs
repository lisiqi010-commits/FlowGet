using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

// Three seconds of synthetic video and audio. All media and playlists are local.
internal static class Media
{
    public static async Task Generate(string root)
    {
        var source = Path.Combine(root, "source.mp4");
        await Tool(root, "ffmpeg", "-nostdin", "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=12:duration=3",
            "-f", "lavfi", "-i", "sine=frequency=770:sample_rate=48000:duration=3",
            "-c:v", "libx264", "-threads:v", "1", "-preset", "ultrafast", "-g", "12", "-sc_threshold", "0",
            "-c:a", "aac", "-b:a", "64k", source);
        foreach (var name in new[] { "ts", "fmp4", "video", "audio", "ranges" })
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, name));
            var args = new List<string> { "-nostdin", "-i", source, "-map", name switch
                { "video" => "0:v", "audio" => "0:a", _ => "0" },
                "-c", "copy", "-f", "hls", "-hls_time", "1", "-hls_playlist_type", "vod",
                "-hls_segment_type", name == "ts" ? "mpegts" : "fmp4" };
            if (name == "ranges") args.AddRange(new[] { "-hls_flags", "single_file" });
            args.Add("index.m3u8");
            await Tool(folder.FullName, "ffmpeg", args.ToArray());
        }
    }

    // Encrypt only our synthetic FFmpeg output. Keys exist solely in the in-memory fixture.
    public static void AddIdentityPlaylists(Dictionary<string, byte[]> files)
    {
        foreach (var name in new[] { "aes-fixed", "aes-sequence", "aes-map" })
        {
            bool rotated = name == "aes-sequence", map = name == "aes-map";
            string plain = map ? "/fmp4/" : "/ts/", prefix = "/" + name + "/";
            using var aes = Aes.Create();
            aes.KeySize = 128;
            byte[] iv = RandomNumberGenerator.GetBytes(16);
            var list = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-TARGETDURATION:1\n#EXT-X-MEDIA-SEQUENCE:65535\n");
            void NewKey(string key)
            {
                aes.GenerateKey();
                files[prefix + key] = aes.Key;
                list.Append($"#EXT-X-KEY:METHOD=AES-128,URI=\"{key}\"");
                if (!rotated) list.Append($",KEYFORMAT=\"identity\",IV=0x{Convert.ToHexString(iv)}");
                list.Append('\n');
            }
            NewKey("first.key");
            if (map)
            {
                list.Append("#EXT-X-MAP:URI=\"init.mp4\"\n");
                files[prefix + "init.mp4"] = aes.EncryptCbc(files[plain + "init.mp4"], iv);
            }
            var parts = Encoding.UTF8.GetString(files[plain + "index.m3u8"])
                .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Where(s => !s.StartsWith('#')).ToArray();
            for (int i = 0; i < parts.Length; i++)
            {
                if (rotated && i == 1) NewKey("next.key");
                if (rotated && i == 2) list.Append("#EXT-X-KEY:METHOD=NONE\n");
                if (rotated)
                {
                    Array.Clear(iv);
                    BinaryPrimitives.WriteInt64BigEndian(iv.AsSpan(8), 65535L + i);
                }
                byte[] segment = files[plain + parts[i]];
                files[prefix + parts[i]] = rotated && i >= 2 ? segment : aes.EncryptCbc(segment, iv);
                list.Append($"#EXTINF:1,\n{parts[i]}\n");
            }
            files[prefix + "index.m3u8"] = Encoding.UTF8.GetBytes(list.Append("#EXT-X-ENDLIST\n").ToString());
        }
    }

    public static async Task Verify(string output)
    {
        using var info = JsonDocument.Parse(await Tool(Path.GetDirectoryName(output)!, "ffprobe",
            "-count_packets", "-show_entries", "stream=codec_name,nb_read_packets:format=format_name,duration",
            "-of", "json", output));
        var format = info.RootElement.GetProperty("format");
        var duration = double.Parse(format.GetProperty("duration").GetString()!, CultureInfo.InvariantCulture);
        var streams = info.RootElement.GetProperty("streams").EnumerateArray().ToDictionary(
            s => s.GetProperty("codec_name").GetString()!,
            s => int.Parse(s.GetProperty("nb_read_packets").GetString()!, CultureInfo.InvariantCulture));
        if (!format.GetProperty("format_name").GetString()!.Contains("mp4") || Math.Abs(duration - 3) > 0.2 ||
            streams.GetValueOrDefault("h264") != 36 || streams.GetValueOrDefault("aac") is < 139 or > 145)
            throw new InvalidDataException("Unexpected reconstructed media: " + info.RootElement);
    }

    private static async Task<string> Tool(string folder, string exe, params string[] args)
    {
        var start = new ProcessStartInfo(exe) { WorkingDirectory = folder, UseShellExecute = false,
            CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var arg in new[] { "-v", "error" }.Concat(args)) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("Cannot run " + exe);
        var stdout = process.StandardOutput.ReadToEndAsync();
        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20)); }
        catch (TimeoutException) { process.Kill(); throw; }
        if (process.ExitCode != 0) throw new IOException($"{exe} returned {process.ExitCode}");
        return await stdout;
    }
}
