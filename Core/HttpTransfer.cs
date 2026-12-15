using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FlowGet.Core;

public static class HttpTransfer
{
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(15),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        MaxAutomaticRedirections = 10
    }) { Timeout = Timeout.InfiniteTimeSpan };

    // A page-specific transfer must stay on the selected media host.
    private static readonly HttpClient MediaClient = new(new SocketsHttpHandler
    {
        UseCookies = false, AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(15),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    }) { Timeout = Timeout.InfiniteTimeSpan };

    private sealed class FullDownloadNeeded : Exception { }
    private sealed class Transient : IOException
    {
        public Transient(string message, Exception? inner = null) : base(message, inner) { }
    }

    // Only the fingerprint is stored. Neither signed links nor response headers
    // need to be copied into the user's download folder.
    private sealed record Piece(long Start, long End)
    {
        public long Done { get; set; }
        public long Remaining => End - Start - Done;
    }
    private sealed record Plan(string Fingerprint, long Size, Piece[] Parts)
    {
        // The part file is pre-sized. A damaged offset that still parses as a
        // plausible number could otherwise leave a silent gap in the result.
        public string? Checksum { get; set; }
        public string CalculateChecksum() =>
            Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(Parts)));
    }

    private sealed class Meter
    {
        private readonly Action<TransferProgress> notify;
        private long next;
        public Meter(Action<TransferProgress> notify) => this.notify = notify;
        public void Update(long bytes, long? total, int connections, bool resumable)
        {
            var now = Environment.TickCount64;
            if (now < next) return;
            next = now + 100;
            notify(new(bytes, total, connections, resumable));
        }
    }

    public static async Task<TransferResult> RunAsync(TransferRequest request,
        Action<TransferProgress> progress, CancellationToken token)
    {
        if (!Uri.TryCreate(request.Url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != "http" && uri.Scheme != "https") || uri.Host.Length == 0 || uri.UserInfo.Length != 0)
            throw new ArgumentException("请使用有效的 HTTP 或 HTTPS 文件直链。");

        var meter = new Meter(progress);
        var full = false;
        int retries = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var response = await GetAsync(uri, full ? null : new RangeHeaderValue(0, 0), null, token, request.SourcePage)
                    .ConfigureAwait(false);
                var name = FileName(response);
                if (response.StatusCode == HttpStatusCode.OK)
                    return await DownloadFullAsync(response, request.PartPath, name, meter, token).ConfigureAwait(false);
                if (full) throw new IOException("服务器没有返回完整文件，请检查下载地址。");

                var range = response.Content.Headers.ContentRange;
                var validator = Validator(response);
                if (!Matches(response, 0, 0) || range?.Length is not long size || size <= 0 || validator == null)
                    throw new FullDownloadNeeded();
                var identity = Fingerprint(request.Url, response, validator);
                response.Dispose();
                return await DownloadPartsAsync(uri, request, name, identity, validator, size, meter, token)
                    .ConfigureAwait(false);
            }
            catch (FullDownloadNeeded) when (!full)
            {
                // Some servers pass the probe but ignore Range or If-Range
                // on the real transfer. Never append a full body to a piece.
                full = true;
            }
            catch (Exception ex) when (ex is Transient or HttpRequestException or OperationCanceledException)
            {
                token.ThrowIfCancellationRequested();
                if (retries == 3)
                {
                    if (ex is Transient) throw;
                    throw new IOException("多次连接失败，请检查网络和链接后重试。" + ex.Message, ex);
                }
                await Task.Delay(600 << retries++, token).ConfigureAwait(false);
            }
        }
    }

    private static async Task<HttpResponseMessage> GetAsync(Uri uri, RangeHeaderValue? range,
        RangeConditionHeaderValue? validator, CancellationToken token, Uri? sourcePage)
    {
        using var message = new HttpRequestMessage(HttpMethod.Get, uri);
        message.Headers.UserAgent.ParseAdd("FlowGet/1.2");
        message.Headers.Referrer = sourcePage;
        message.Headers.AcceptEncoding.ParseAdd("identity");
        message.Headers.Range = range;
        message.Headers.IfRange = validator;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var response = await (sourcePage == null ? Client : MediaClient).SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
            .ConfigureAwait(false);
        try
        {
            int code = (int)response.StatusCode;
            if (code is 408 or 429 || code >= 500)
                throw new Transient($"服务器暂时不可用（HTTP {code}），请稍后重试。");
            if (range != null && code is 400 or 403 or 405 or 412 or 416)
                throw new FullDownloadNeeded();
            if (code is 401 or 403)
                throw new IOException($"服务器拒绝访问（HTTP {code}），请检查是否需要登录或重新获取链接。");
            if (code is 404 or 410)
                throw new IOException($"找不到文件（HTTP {code}），请检查链接是否已过期。");
            if (code != 200 && code != 206)
                throw new IOException($"无法下载（HTTP {code}），请检查文件直链。");
            if (response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() is "text/html" or "application/xhtml+xml")
                throw new IOException("链接返回了网页，请复制实际文件的下载地址。");
            if (response.Content.Headers.ContentEncoding.Any(e => !e.Equals("identity", StringComparison.OrdinalIgnoreCase)))
                throw new IOException("服务器对文件进行了额外编码，请尝试其他直链。");
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private static RangeConditionHeaderValue? Validator(HttpResponseMessage response)
    {
        if (response.Headers.ETag is { IsWeak: false } tag && tag.Tag != "*")
            return new RangeConditionHeaderValue(tag);
        if (response.Content.Headers.LastModified is { } date)
            return new RangeConditionHeaderValue(date);
        return null;
    }

    private static string Fingerprint(string url, HttpResponseMessage response, RangeConditionHeaderValue validator)
    {
        var data = url + "\n" + response.RequestMessage?.RequestUri?.AbsoluteUri + "\n" +
            validator + "\n" + response.Headers.ETag;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(data)));
    }

    private static bool Matches(HttpResponseMessage response, long first, long last)
    {
        var range = response.Content.Headers.ContentRange;
        return response.StatusCode == HttpStatusCode.PartialContent &&
            range != null && range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) &&
            range.From == first && range.To == last &&
            (response.Content.Headers.ContentLength is not long length || length == last - first + 1);
    }

    private static async Task<TransferResult> DownloadFullAsync(HttpResponseMessage response, string path,
        string name, Meter meter, CancellationToken token)
    {
        if (response.Content.Headers.ContentRange != null)
            throw new IOException("服务器返回了不完整的文件，请尝试其他链接。");
        token.ThrowIfCancellationRequested();
        var size = response.Content.Headers.ContentLength;
        File.Delete(path + ".json");
        using var output = OpenOutput(path, false);
        long bytes = 0;
        meter.Update(0, size, 1, false);
        await CopyAsync(response, output, 0, size, n =>
        {
            bytes += n;
            meter.Update(bytes, size, 1, false);
        }, token).ConfigureAwait(false);
        output.Flush(true);
        token.ThrowIfCancellationRequested();
        return new(name, bytes);
    }

    private static FileStream OpenOutput(string path, bool resume) =>
        new(path, resume ? FileMode.Open : FileMode.Create, FileAccess.Write, FileShare.None,
            1, FileOptions.Asynchronous | FileOptions.RandomAccess);

    private static Plan? Load(string path, string fingerprint, long size)
    {
        var info = new FileInfo(path + ".json");
        if (!info.Exists || info.Length > 16 * 1024 || !File.Exists(path) || new FileInfo(path).Length != size)
            return null;
        try
        {
            var plan = JsonSerializer.Deserialize<Plan>(File.ReadAllBytes(info.FullName));
            if (plan?.Fingerprint != fingerprint || plan.Size != size || plan.Parts == null ||
                plan.Parts.Length is < 1 or > 16) return null;
            long start = 0;
            foreach (var part in plan.Parts)
            {
                if (part == null || part.Start != start || part.End <= start || part.End > size ||
                    part.Done < 0 || part.Done > part.End - start) return null;
                start = part.End;
            }
            return start == size && plan.Checksum == plan.CalculateChecksum() ? plan : null;
        }
        catch (JsonException) { return null; }
    }

    private static Plan Create(string fingerprint, long size, int connections)
    {
        int count = (int)Math.Clamp(size / (512 * 1024), 1, connections);
        long span = size / count;
        return new(fingerprint, size, Enumerable.Range(0, count)
            .Select(i => new Piece(i * span, i == count - 1 ? size : (i + 1) * span)).ToArray());
    }

    private static async Task<TransferResult> DownloadPartsAsync(Uri uri, TransferRequest request, string name,
        string fingerprint, RangeConditionHeaderValue validator, long size, Meter meter, CancellationToken token)
    {
        var path = request.PartPath;
        var max = Math.Clamp(request.Connections, 1, 16);
        var existing = Load(path, fingerprint, size);
        var plan = existing ?? Create(fingerprint, size, max);
        var sidecar = path + ".json";
        token.ThrowIfCancellationRequested();
        if (existing == null) File.Delete(sidecar);
        using var output = OpenOutput(path, existing != null);
        if (existing == null) output.SetLength(size);

        // Write offsets only after the corresponding writes have reached disk.
        // The old sidecar remains valid until the atomic replacement.
        long nextSave = 0;
        void Save()
        {
            output.Flush(true);
            plan.Checksum = plan.CalculateChecksum();
            var data = JsonSerializer.SerializeToUtf8Bytes(plan);
            using (var tmp = new FileStream(sidecar + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
            {
                tmp.Write(data);
                tmp.Flush(true);
            }
            File.Move(sidecar + ".tmp", sidecar, true);
            nextSave = Environment.TickCount64 + 2000;
        }

        long bytes = plan.Parts.Sum(p => p.Done);
        var queue = new Queue<Piece>(plan.Parts.Where(p => p.Remaining > 0));
        int workers = Math.Min(max, queue.Count);
        meter.Update(bytes, size, workers, true);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        ExceptionDispatchInfo? failure = null;
        async Task Worker()
        {
            try
            {
                while (true)
                {
                    cancel.Token.ThrowIfCancellationRequested();
                    Piece piece;
                    lock (queue)
                    {
                        if (queue.Count == 0) return;
                        piece = queue.Dequeue();
                    }
                    long start = piece.Start + piece.Done;
                    using var response = await GetAsync(uri, new RangeHeaderValue(start, piece.End - 1),
                        validator, cancel.Token, request.SourcePage).ConfigureAwait(false);
                    if (!Matches(response, start, piece.End - 1) || response.Content.Headers.ContentRange?.Length != size ||
                        Validator(response) is not { } current || Fingerprint(request.Url, response, current) != fingerprint)
                        throw new FullDownloadNeeded();
                    await CopyAsync(response, output, start, piece.Remaining, n =>
                    {
                        lock (queue)
                        {
                            piece.Done += n;
                            bytes += n;
                            meter.Update(bytes, size, workers, true);
                            if (Environment.TickCount64 >= nextSave) Save();
                        }
                    }, cancel.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                if (Interlocked.CompareExchange(ref failure, ExceptionDispatchInfo.Capture(ex), null) == null)
                    cancel.Cancel();
            }
            finally
            {
                lock (queue) workers--;
            }
        }

        Save();
        var tasks = new Task[workers];
        for (int i = 0; i < tasks.Length; i++) tasks[i] = Worker();
        await Task.WhenAll(tasks).ConfigureAwait(false);
        Save();
        token.ThrowIfCancellationRequested();
        failure?.Throw();
        if (bytes != size) throw new Transient("文件未完整传输，请重试。");
        return new(name, size);
    }

    private static async Task CopyAsync(HttpResponseMessage response, FileStream output, long start, long? expected,
        Action<int> onWritten, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        long received = 0;
        int pending = 0;
        try
        {
            while (true)
            {
                int count;
                try
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(30));
                    count = await stream.ReadAsync(buffer.AsMemory(), timeout.Token).ConfigureAwait(false);
                    timeout.CancelAfter(Timeout.Infinite);
                }
                catch (IOException ex) { throw new Transient("下载连接中断，请检查网络后重试。", ex); }
                if (count == 0) break;
                if (expected.HasValue && count > expected.Value - received)
                    throw new IOException("服务器返回的数据超过预期大小，已停止下载。");
                await RandomAccess.WriteAsync(output.SafeFileHandle, buffer.AsMemory(0, count),
                    start + received, token).ConfigureAwait(false);
                received += count;
                // A chunked response may contain extra bytes or fail on its
                // terminating chunk. Don't checkpoint the piece as complete
                // until the HTTP stream has cleanly reached EOF.
                if (received == expected) pending = count;
                else onWritten(count);
            }
            if (expected.HasValue && received != expected)
                throw new Transient("连接提前中断，下载的文件不完整，请重试。");
            if (pending != 0) onWritten(pending);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static string FileName(HttpResponseMessage response)
    {
        var header = response.Content.Headers.ContentDisposition;
        var name = header?.FileNameStar ?? header?.FileName;
        if (string.IsNullOrWhiteSpace(name))
            name = Uri.UnescapeDataString(response.RequestMessage?.RequestUri?.Segments.LastOrDefault() ?? "");
        name = name.Trim('"').Replace('\\', '/').Split('/').Last();
        var invalid = Path.GetInvalidFileNameChars();
        name = new string(name.Select(c => invalid.Contains(c) || char.IsControl(c) ||
            c is >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069' ? '_' : c).ToArray()).Trim().TrimEnd('.', ' ');
        return string.IsNullOrWhiteSpace(name) ? "download" : name;
    }
}
