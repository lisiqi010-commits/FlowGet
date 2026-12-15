using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FlowGet.Core;

// Finite clear or public identity AES-128 playlists (RFC 8216 sections 4.3.2.4 and 5).
// FFmpeg never receives a URL, key or playlist.
// Use fixed demuxers on locally assembled media, then copy tracks into MP4.
public static class HlsTransfer
{
    private sealed record Slice(long Start, long End);
    private sealed record Identity(Uri Uri, byte[]? IV);
    private sealed record Part(Uri Url, Slice? Range, bool Init, Identity? Identity, ulong Sequence);
    private sealed record Track(List<Part> Parts);
    private sealed record Playlist(Uri Url, string[] Lines);
    private sealed record Variant(Uri Url, long Bandwidth, bool Video, string? Audio);
    private sealed record Audio(string? Group, bool Default, Uri? Url);
    private sealed class TemporaryFailure : IOException
    {
        internal TemporaryFailure(string message) : base(message) { }
    }

    public static async Task<TransferResult> RunAsync(TransferRequest request,
        Action<TransferProgress> progress, CancellationToken token, Action<int, int>? segments = null)
    {
        token.ThrowIfCancellationRequested();
        var source = Resolve(null, request.Url);
#if FLOWGET_MAC
        var ffmpeg = MacStorage.FFmpeg();
#else
        var ffmpeg = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "WinGet", "Links", "ffmpeg.exe");
        if (!Path.IsPathFullyQualified(ffmpeg) || !File.Exists(ffmpeg))
            throw new IOException("合并视频需要 FFmpeg，请通过 WinGet 安装 Gyan.FFmpeg。");
#endif
        var path = Path.GetFullPath(request.PartPath);
        var video = path + ".video";
        var audio = path + ".audio";
        bool success = false;
        try
        {
            using var client = MakeClient(source);
            var playlist = await ReadList(client, source, token);
            var name = SuggestedName(playlist.Url);
            Uri? alternate = null;
            for (int depth = 0; playlist.Lines.Any(line => line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal)); depth++)
            {
                if (depth >= 3) throw new IOException("播放列表嵌套过多或存在循环。");
                var (variant, audioUrl) = Choose(playlist);
                alternate ??= audioUrl;
                playlist = await ReadList(client, variant, token);
            }

            var primary = Parse(playlist);
            var secondary = alternate == null ? null : Parse(await ReadList(client, alternate, token));
            int total = primary.Parts.Count(p => !p.Init) + (secondary?.Parts.Count(p => !p.Init) ?? 0);
            int done = 0;
            long bytes = 0, nextReport = 0;
            segments?.Invoke(0, total);
            progress(new(0, null, 1, false));

            async Task Download(Track track, string file)
            {
                using var keys = new IdentityKeys();
                await using var output = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.None,
                    128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                foreach (var part in track.Parts)
                {
                    token.ThrowIfCancellationRequested();
                    long offset = output.Position;
                    long previous = bytes;
                    for (int attempt = 0; ; attempt++)
                    {
                        try
                        {
                            void Report(int n)
                            {
                                bytes += n;
                                var now = Environment.TickCount64;
                                if (now < nextReport) return;
                                progress(new(bytes, null, 1, false));
                                nextReport = now + 100;
                            }
                            if (part.Identity != null)
                                await keys.CopySegment(client, part, output, Report, token);
                            else
                                await Fetch(client, part.Url, part.Range, output, 512L << 20, Report, token);
                            break;
                        }
                        catch (Exception e) when (attempt < 2 && !token.IsCancellationRequested &&
                            e is TemporaryFailure or HttpRequestException or OperationCanceledException)
                        {
                            // Only retry this one segment. Never append the same partial segment twice.
                            output.Position = offset;
                            output.SetLength(offset);
                            bytes = previous;
                            await Task.Delay(450 << attempt, token);
                        }
                    }
                    if (!part.Init) segments?.Invoke(++done, total);
                }
            }

            await Download(primary, video);
            if (secondary != null) await Download(secondary, audio);
            progress(new(bytes, null, 0, false));
            await Remux(ffmpeg, path, video, secondary == null ? null : audio, token);
            token.ThrowIfCancellationRequested();
            var size = new FileInfo(path).Length;
            if (size == 0) throw new IOException("生成的视频为空，请检查视频链接。");
            success = true;
            return new(name, size);
        }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
        {
            throw new IOException("视频传输或合并超时，请稍后重试。", ex);
        }
        catch (HttpRequestException ex)
        {
            token.ThrowIfCancellationRequested();
            throw new IOException("视频连接失败，请检查网络和分片地址。仅允许访问公网或原链接指定的本地服务。", ex);
        }
        catch (CryptographicException)
        {
            throw new IOException("AES-128 视频分片不完整或与播放列表提供的密钥不匹配。");
        }
        finally
        {
            Remove(video);
            Remove(audio);
            if (!success) Remove(path);
        }
    }

    private static void Remove(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { } // Queue cleanup can retry if another program is scanning the file.
        catch (UnauthorizedAccessException) { }
    }

    private static string SuggestedName(Uri source)
    {
        string name = Uri.UnescapeDataString(source.Segments.LastOrDefault() ?? "");
        name = name.Replace('\\', '/').Split('/').Last();
        name = Path.GetFileNameWithoutExtension(name);
        name = new string(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ||
            char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format ? '_' : c).ToArray())
            .Trim().TrimEnd('.', ' ');
        return (name.Length is 0 or > 150 ? "视频" : name) + ".mp4";
    }

    private static Uri Resolve(Uri? parent, string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 24576 || value.Any(char.IsControl)
            || !Uri.TryCreate(parent, value, out var url) || url.Scheme is not ("http" or "https")
            || url.UserInfo.Length > 0 || url.Host.Length == 0)
            throw new IOException("播放列表中有无效地址，仅支持 HTTP 或 HTTPS。");
        return url;
    }

    // Validate the actual addresses used by the socket, including after every
    // redirect. No second DNS lookup is made between checking and connecting.
    private static HttpClient MakeClient(Uri origin)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            AutomaticDecompression = DecompressionMethods.All,
            ConnectCallback = async (context, token) =>
            {
                var endpoint = context.DnsEndPoint;
                var current = context.InitialRequestMessage.RequestUri!;
                bool directLocal = current.Scheme == origin.Scheme && current.IdnHost == origin.IdnHost
                    && current.Port == origin.Port;
                var addresses = await Dns.GetHostAddressesAsync(endpoint.Host, token);
                var allowed = addresses.Where(ip => Public(ip) || (directLocal &&
                    (origin.IsLoopback && IPAddress.IsLoopback(ip) ||
                    IPAddress.TryParse(origin.IdnHost, out var literal) && literal.Equals(ip)))).ToArray();
                if (allowed.Length == 0) throw new IOException("不允许播放列表访问其他本地服务。");
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(allowed, endpoint.Port, token);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch { socket.Dispose(); throw; }
            }
        };
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private static bool Public(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        var b = ip.GetAddressBytes();
        if (b.Length == 16)
            return (b[0] & 0xe0) == 0x20 && !ip.IsIPv6Teredo &&
                !(b[0] == 0x20 && b[1] == 0x02) && !(b[0] == 0x20 && b[1] == 1 && b[2] == 13 && b[3] == 184);
        return b[0] is not (0 or 10 or 127) && b[0] < 224
            && !(b[0] == 100 && b[1] is >= 64 and <= 127)
            && !(b[0] == 169 && b[1] == 254)
            && !(b[0] == 172 && b[1] is >= 16 and <= 31)
            && !(b[0] == 192 && b[1] is 0 or 168)
            && !(b[0] == 198 && b[1] is 18 or 19 or 51)
            && !(b[0] == 203 && b[1] == 0 && b[2] == 113);
    }

    private static async Task<Uri> Fetch(HttpClient client, Uri uri, Slice? range, Stream output,
        long limit, Action<int>? report, CancellationToken token, bool keyFile = false)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        var ct = timeout.Token;
        for (int redirects = 0; redirects <= 8; redirects++)
        {
            if (keyFile) CheckIdentityUri(uri);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            using var message = new HttpRequestMessage(HttpMethod.Get, uri);
            message.Headers.UserAgent.ParseAdd("FlowGet/1.0");
            if (range != null) message.Headers.Range = new RangeHeaderValue(range.Start, range.End);
            using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
            int code = (int)response.StatusCode;
            if (code is 301 or 302 or 303 or 307 or 308)
            {
                uri = Resolve(uri, response.Headers.Location?.OriginalString ?? "");
                continue;
            }
            if (code is 401 or 403)
                throw new IOException(keyFile ? "AES-128 密钥需要登录或授权，仅支持公开的密钥文件。" :
                    $"视频访问被拒（HTTP {code}），请检查链接是否过期或需要登录。");
            if (code is 408 or 429 || code >= 500)
                throw new TemporaryFailure($"视频服务器暂时不可用（HTTP {code}）。");
            if (code is not (200 or 206)) throw new IOException(keyFile ? $"无法获取公开的 AES-128 密钥（HTTP {code}）。" :
                $"无法下载播放列表或分片（HTTP {code}）。");
            if (response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() is "text/html" or "application/xhtml+xml")
                throw new IOException("视频链接返回了网页，请提供可直接访问的 m3u8 链接。");
            var receivedRange = response.Content.Headers.ContentRange;
            if (range == null ? code != 200 || receivedRange != null :
                code != 206 || receivedRange?.From != range.Start || receivedRange.To != range.End ||
                !receivedRange.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase))
                throw new IOException("视频分片的字节范围不匹配。");
            long? expected = range == null ? response.Content.Headers.ContentLength : range.End - range.Start + 1;
            if (keyFile && expected is not (null or 16)) throw InvalidKey();
            if (expected > limit) throw new IOException("播放列表或单个分片过大。");
            using var input = await response.Content.ReadAsStreamAsync(ct);
            var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(64 * 1024);
            long count = 0;
            try
            {
                while (true)
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(30));
                    int n;
                    try { n = await input.ReadAsync(buffer.AsMemory(), ct); }
                    catch (IOException) { throw new TemporaryFailure("视频分片传输中断，请重试。"); }
                    if (n == 0) break;
                    count += n;
                    if (keyFile && count > 16) throw InvalidKey();
                    if (count > limit || count > expected) throw new IOException("播放列表或分片大小异常。");
                    await output.WriteAsync(buffer.AsMemory(0, n), ct);
                    report?.Invoke(n);
                }
            }
            finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer, clearArray: keyFile); }
            if (keyFile && count != 16) throw InvalidKey();
            if (count == 0 || (expected.HasValue && count != expected))
                throw new TemporaryFailure("播放列表或分片不完整。");
            return uri;
        }
        throw new IOException("视频链接的重定向次数过多。");
    }

    private static IOException InvalidKey() => new("公开的 AES-128 密钥文件必须恰好包含 16 字节。");

    private static void CheckIdentityUri(Uri url)
    {
        if (!url.IsLoopback && (url.Scheme != "https" ||
            (IPAddress.TryParse(url.IdnHost, out var address) && !Public(address))))
            throw new IOException("只支持播放列表直接提供的公网 HTTPS 密钥文件。");
        string name = Uri.UnescapeDataString(url.IdnHost + url.PathAndQuery);
        if (new[] { "license", "licence", "widevine", "fairplay", "playready", "clearkey", "/drm/", "drm." }
            .Any(word => name.Contains(word, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("不支持 DRM 或许可证服务地址。");
    }

    private static Identity? ParseIdentity(Uri playlist, string declaration)
    {
        var attrs = Attributes(declaration);
        string? method = attrs.GetValueOrDefault("METHOD");
        if (method == "NONE" && attrs.Count == 1) return null;
        if (method?.StartsWith("SAMPLE-AES", StringComparison.Ordinal) == true)
            throw new IOException("暂不支持 SAMPLE-AES 样本加密视频。");
        if (attrs.GetValueOrDefault("KEYFORMAT", "identity") != "identity")
            throw new IOException("不支持 DRM 或非 identity 的密钥格式。");
        if (method != "AES-128" || !attrs.TryGetValue("URI", out var raw) ||
            !attrs.GetValueOrDefault("KEYFORMATVERSIONS", "1").Split('/').Contains("1") ||
            attrs.Keys.Any(k => k is not ("METHOD" or "URI" or "IV" or "KEYFORMAT" or "KEYFORMATVERSIONS")))
            throw new IOException("此播放列表的密钥声明无效，或使用了不支持的加密方式。");
        Uri url;
        try { url = Resolve(playlist, raw); }
        catch (IOException) { throw new IOException("不支持此密钥地址，仅支持公开的 HTTPS 文件。"); }
        CheckIdentityUri(url);
        byte[]? iv = null;
        if (attrs.TryGetValue("IV", out var value))
        {
            if (!value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) || value.Length is < 3 or > 34 ||
                !value[2..].All(Uri.IsHexDigit))
                throw new IOException("播放列表的 AES-128 初始化向量 IV 无效。");
            iv = Convert.FromHexString(value[2..].PadLeft(32, '0'));
        }
        return new(url, iv);
    }

    // Keep only one 16-byte key per track. No persistent cache and no paths or
    // command-line arguments containing the key. A new tag may rotate the key.
    private sealed class IdentityKeys : IDisposable
    {
        private readonly byte[] key = new byte[16];
        private Identity? active;

        public async Task CopySegment(HttpClient client, Part part, Stream output, Action<int> report, CancellationToken token)
        {
            var identity = part.Identity!;
            if (!ReferenceEquals(identity, active))
            {
                CryptographicOperations.ZeroMemory(key);
                active = null;
                using var target = new MemoryStream(key);
                target.SetLength(0);
                await Fetch(client, identity.Uri, null, target, 16, null, token, keyFile: true);
                active = identity;
            }

            var iv = identity.IV ?? new byte[16];
            if (identity.IV == null) BinaryPrimitives.WriteUInt64BigEndian(iv.AsSpan(8), part.Sequence);
            using var aes = Aes.Create();
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            using var transform = aes.CreateDecryptor(key, iv);
            var stream = new CryptoStream(output, transform, CryptoStreamMode.Write, leaveOpen: true);
            try
            {
                await Fetch(client, part.Url, part.Range, stream, 512L << 20, report, token);
            }
            catch
            {
                // A truncated network response may itself cause a padding error
                // on disposal. Preserve the failure so the caller can retry it.
                try { stream.Dispose(); } catch (CryptographicException) { }
                throw;
            }
            await stream.DisposeAsync();
        }

        public void Dispose() => CryptographicOperations.ZeroMemory(key);
    }

    private static async Task<Playlist> ReadList(HttpClient client, Uri url, CancellationToken token)
    {
        using var buffer = new MemoryStream();
        url = await Fetch(client, url, null, buffer, 4L << 20, null, token);
        string text;
        try { text = new UTF8Encoding(false, true).GetString(buffer.GetBuffer(), 0, (int)buffer.Length); }
        catch (DecoderFallbackException) { throw new IOException("播放列表应为 UTF-8 格式。"); }
        var lines = text.TrimStart('\uFEFF').Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (lines.FirstOrDefault() != "#EXTM3U" || lines.Length > 100000)
            throw new IOException("链接未返回有效的 m3u8 播放列表，或列表过长。");
        bool master = lines.Any(line => line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal));
        foreach (var line in lines)
        {
            if (line.StartsWith("#EXT-X-SESSION-KEY:", StringComparison.Ordinal))
                throw new IOException("暂不支持带 EXT-X-SESSION-KEY 会话密钥的播放列表。");
            if (master && line.StartsWith("#EXT-X-KEY:", StringComparison.Ordinal))
                throw new IOException("主播放列表不应包含分片密钥。");
            if (line == "#EXT-X-DISCONTINUITY") throw new IOException("暂不支持时间轴有跳变的视频。");
        }
        return new(url, lines);
    }

    // Quoted attribute values may themselves contain commas (CODECS, URIs).
    private static Dictionary<string, string> Attributes(string line)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        int index = line.IndexOf(':') + 1;
        while (index < line.Length)
        {
            int eq = line.IndexOf('=', index);
            if (eq < 0) throw new IOException("播放列表属性格式错误。");
            string name = line[index..eq].Trim();
            index = eq + 1;
            bool quoted = index < line.Length && line[index] == '"';
            if (quoted) index++;
            int end = line.IndexOf(quoted ? '"' : ',', index);
            if (end < 0 && quoted) throw new IOException("播放列表属性引号不匹配。");
            if (end < 0) end = line.Length;
            if (!values.TryAdd(name, line[index..end].Trim())) throw new IOException("播放列表属性重复。");
            index = end + (quoted ? 2 : 1);
        }
        return values;
    }

    private static (Uri Url, Uri? Audio) Choose(Playlist playlist)
    {
        var variants = new List<Variant>();
        var tracks = new List<Audio>();
        Dictionary<string, string>? pending = null;
        foreach (var line in playlist.Lines)
        {
            if (line.StartsWith("#EXT-X-MEDIA:", StringComparison.Ordinal))
            {
                var attrs = Attributes(line);
                if (attrs.GetValueOrDefault("TYPE") == "AUDIO")
                    tracks.Add(new(attrs.GetValueOrDefault("GROUP-ID"), attrs.GetValueOrDefault("DEFAULT") == "YES",
                        attrs.TryGetValue("URI", out var uri) ? Resolve(playlist.Url, uri) : null));
            }
            else if (line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal)) pending = Attributes(line);
            else if (line[0] != '#' && pending != null)
            {
                long.TryParse(pending.GetValueOrDefault("BANDWIDTH"), out var rate);
                bool video = pending.ContainsKey("RESOLUTION") ||
                    (pending.TryGetValue("CODECS", out var codecs) &&
                        codecs.Split(',').Any(c => c.Trim().Split('.')[0] is "avc1" or "avc3" or "hvc1" or "hev1" or "av01" or "vp09"));
                variants.Add(new(Resolve(playlist.Url, line), rate, video, pending.GetValueOrDefault("AUDIO")));
                pending = null;
            }
        }
        var selected = variants.OrderByDescending(v => v.Video).ThenByDescending(v => v.Bandwidth).FirstOrDefault()
            ?? throw new IOException("主播放列表没有可用的视频轨道。");
        Audio? audio = selected.Audio == null ? null :
            tracks.Where(t => t.Group == selected.Audio).OrderByDescending(t => t.Default).FirstOrDefault()
            ?? throw new IOException("播放列表缺少对应的音频轨道。");
        return (selected.Url, audio?.Url);
    }

    private static Track Parse(Playlist playlist)
    {
        if (!playlist.Lines.Contains("#EXT-X-ENDLIST"))
            throw new IOException("没有结束标记，暂不支持直播或仍在更新的播放列表。");
        var parts = new List<Part>();
        bool pending = false;
        string? range = null;
        Identity? identity = null;
        ulong sequence = 0;
        bool sequenceSet = false, hasMedia = false;
        void Add(string text, string? bytes, bool init)
        {
            var uri = Resolve(playlist.Url, text);
            Slice? slice = null;
            if (bytes != null)
            {
                string[] fields = bytes.Split('@');
                long start = -1;
                if (fields.Length == 1 && parts.LastOrDefault() is { Range: { } previous } prev && prev.Url == uri)
                    start = previous.End + 1;
                if ((fields.Length == 2 && !long.TryParse(fields[1], out start)) ||
                    !long.TryParse(fields[0], out long size) || size <= 0 || start < 0 || size > long.MaxValue - start)
                    throw new IOException("播放列表的分片范围无效。");
                slice = new(start, start + size - 1);
            }
            if (init && identity is { IV: null })
                throw new IOException("AES-128 初始化片段需要播放列表明确指定 IV。");
            if (!init && hasMedia)
            {
                if (sequence == ulong.MaxValue) throw new IOException("视频分片序号过大。");
                sequence++;
            }
            if (!init) hasMedia = true;
            parts.Add(new(uri, slice, init, identity, sequence));
        }

        foreach (string line in playlist.Lines)
        {
            if (line.StartsWith("#EXT-X-KEY:", StringComparison.Ordinal))
                identity = ParseIdentity(playlist.Url, line);
            else if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.Ordinal))
            {
                if (sequenceSet || hasMedia || !ulong.TryParse(line.AsSpan(line.IndexOf(':') + 1),
                    NumberStyles.None, CultureInfo.InvariantCulture, out sequence))
                    throw new IOException("视频播放列表的分片序号无效。");
                sequenceSet = true;
            }
            else if (line.StartsWith("#EXT-X-MAP:", StringComparison.Ordinal))
            {
                var attrs = Attributes(line);
                if (parts.Count != 0 || !attrs.TryGetValue("URI", out var map))
                    throw new IOException("暂不支持多个视频初始化片段。");
                Add(map, attrs.GetValueOrDefault("BYTERANGE"), true);
            }
            else if (line.StartsWith("#EXT-X-BYTERANGE:", StringComparison.Ordinal)) range = line[(line.IndexOf(':') + 1)..];
            else if (line.StartsWith("#EXTINF:", StringComparison.Ordinal)) pending = true;
            else if (line[0] != '#')
            {
                if (!pending) throw new IOException("播放列表的分片格式不正确。");
                Add(line, range, false);
                pending = false;
                range = null;
            }
        }
        if (pending || !parts.Any(p => !p.Init)) throw new IOException("播放列表没有完整的视频分片。");
        return new(parts);
    }

    private static async Task Remux(string exe, string output, string video, string? audio, CancellationToken token)
    {
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(exe)!,
            RedirectStandardError = true
        };
        void Args(params string[] args)
        {
            foreach (var arg in args) start.ArgumentList.Add(arg);
        }
        void Input(string file)
        {
            using var stream = File.OpenRead(file);
            var head = new byte[12];
            if (stream.Read(head) != head.Length) throw new IOException("视频分片过短。");
            string box = Encoding.ASCII.GetString(head, 4, 4);
            string format = box is "ftyp" or "styp" or "moov" ? "mov" :
                head[0] == 0x47 ? "mpegts" : head[0] == 0xff && (head[1] & 0xf0) == 0xf0 ? "aac" :
                throw new IOException("无法识别视频或音频分片，仅支持 MPEG-TS、fMP4 和 AAC。");
            Args("-protocol_whitelist", "file", "-f", format);
            if (format == "mov") Args("-enable_drefs", "0", "-use_absolute_path", "0");
            Args("-i", file);
        }
        Args("-nostdin", "-hide_banner", "-loglevel", "error", "-xerror", "-y");
        Input(video);
        if (audio != null) Input(audio);
        Args("-map", "0:v:0", "-map", audio == null ? "0:a:0?" : "1:a:0", "-map_metadata", "-1",
            "-map_chapters", "-1", "-c", "copy", "-movflags", "+faststart", "-f", "mp4", output);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(30));
        token.ThrowIfCancellationRequested();
        using var ffmpeg = Process.Start(start) ?? throw new IOException("无法启动 FFmpeg。");
        var drain = ffmpeg.StandardError.BaseStream.CopyToAsync(Stream.Null);
        try { await ffmpeg.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            try { ffmpeg.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            await ffmpeg.WaitForExitAsync();
            throw;
        }
        await drain;
        if (ffmpeg.ExitCode != 0) throw new IOException("视频合并失败，分片不完整或编码与 MP4 不兼容。");
    }
}
