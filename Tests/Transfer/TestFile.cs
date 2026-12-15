using Microsoft.AspNetCore.Http;
using System.Net.Http.Headers;

// Controlled responses from an in-memory file, including protocol and transport faults.
internal sealed class TestFile
{
    private readonly string tag;
    private int active, peak, faulted, full;
    private long requested;
    public byte[] Bytes { get; }
    public bool Throttled { get; set; }
    public long Requested => Interlocked.Read(ref requested);
    public int Peak => Volatile.Read(ref peak);
    public bool Faulted => Volatile.Read(ref faulted) != 0;
    public bool FullDownload => Volatile.Read(ref full) != 0;
    public TaskCompletionSource Stalled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TestFile(byte[] bytes, int version = 1)
    {
        Bytes = bytes;
        tag = $"\"v{version}\"";
    }

    public async Task Serve(HttpContext context)
    {
        var req = context.Request;
        var res = context.Response;
        string scenario = req.Path.Value!.Split('/')[1];
        switch (scenario)
        {
            case "404": res.StatusCode = 404; return;
            case "html":
                res.ContentType = "text/html; charset=utf-8";
                await res.WriteAsync("<html><title>Sign in</title></html>");
                return;
            case "redirect":
                res.Redirect("/attachment/data");
                return;
            case "attachment":
                res.Headers.ContentDisposition = "attachment; filename=other.zip; filename*=UTF-8''%E6%B5%8B%E8%AF%95%E5%8C%85.zip";
                break;
            case "busy" when Interlocked.Exchange(ref faulted, 1) == 0:
                res.StatusCode = 503;
                return;
        }

        res.ContentType = "application/octet-stream";
        if (scenario == "last-modified")
            res.Headers.LastModified = "Wed, 21 Oct 2015 07:28:00 GMT";
        else if (scenario != "no-validator")
            res.Headers.ETag = tag;

        int start = 0, end = Bytes.Length - 1;
        bool probe = req.Headers.Range == "bytes=0-0";
        if (RangeHeaderValue.TryParse(req.Headers.Range, out var header) &&
            scenario is not ("ignore-range" or "chunked") &&
            (scenario != "range-disabled-later" || probe) &&
            (!req.Headers.ContainsKey("If-Range") || req.Headers.IfRange == tag ||
                req.Headers.IfRange == res.Headers.LastModified))
        {
            var range = header.Ranges.Single();
            start = checked((int)(range.From ?? 0));
            end = Math.Min(end, checked((int)(range.To ?? end)));
            if (start > end)
            {
                res.StatusCode = 416;
                res.Headers.ContentRange = $"bytes */{Bytes.Length}";
                return;
            }
            if (scenario == "wrong-range" && !probe && start < end) start++;
            res.StatusCode = 206;
            res.Headers.ContentRange = $"bytes {start}-{end}/{Bytes.Length}";
        }

        int size = end - start + 1;
        if (scenario != "chunked") res.ContentLength = size;
        if (req.Method == "HEAD") return;
        if (!req.Headers.ContainsKey("Range")) Interlocked.Exchange(ref full, 1);
        if (size > 1) Interlocked.Add(ref requested, size);
        if (scenario == "stall" && size > 1)
        {
            await res.Body.WriteAsync(Bytes.AsMemory(start, 1));
            Stalled.TrySetResult();
            await Task.Delay(Timeout.Infinite, context.RequestAborted);
            return;
        }
        if (scenario == "disconnect" && size > 32768 && Interlocked.Exchange(ref faulted, 1) == 0)
        {
            await res.Body.WriteAsync(Bytes.AsMemory(start, 32768));
            context.Abort();
            return;
        }

        int count = Interlocked.Increment(ref active);
        try
        {
            if (scenario is "parallel" or "last-modified" && size > 1)
            {
                lock (Bytes) peak = Math.Max(peak, count);
                await Task.Delay(90, context.RequestAborted);
            }
            for (int i = start; i <= end; i += 65536)
            {
                if (Throttled) await Task.Delay(10, context.RequestAborted);
                await res.Body.WriteAsync(Bytes.AsMemory(i, Math.Min(65536, end - i + 1)), context.RequestAborted);
            }
        }
        finally { Interlocked.Decrement(ref active); }
    }
}
