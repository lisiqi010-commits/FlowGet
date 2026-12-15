using FlowGet.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using System.Net;
using System.Text;

// dotnet run --project Tests/Hls -c Release (requires ffmpeg and ffprobe)
var temp = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "FlowGet-Hls-" + Guid.NewGuid().ToString("N")));
try
{
    await Media.Generate(temp.FullName);
    return await Test(temp.FullName);
}
finally
{
    if (Path.TrimEndingDirectorySeparator(temp.Parent!.FullName) ==
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())))
        temp.Delete(recursive: true);
}

static async Task<int> Test(string root)
{
    var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
        .ToDictionary(p => "/" + Path.GetRelativePath(root, p).Replace('\\', '/'), File.ReadAllBytes);
    Media.AddIdentityPlaylists(files);
    var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    int forbidden = 0, ranges = 0, retries = 0, keys = 0;
    var builder = WebApplication.CreateBuilder();
    builder.Logging.ClearProviders();
    builder.WebHost.ConfigureKestrel(k =>
    {
        k.Listen(IPAddress.Loopback, 0);
        k.Listen(IPAddress.Loopback, 0); // A different origin, used only for the rejection case.
    });
    await using var app = builder.Build();
    app.Run(async context =>
    {
        var path = context.Request.Path.Value!;
        if (path == "/redirect.m3u8") { context.Response.Redirect("/ts/index.m3u8"); return; }
        if (path == "/stall.ts")
        {
            stalled.TrySetResult();
            await Task.Delay(Timeout.Infinite, context.RequestAborted);
            return;
        }
        if (path is "/blocked.ts" or "/blocked.key" or "/license") Interlocked.Increment(ref forbidden);
        if (path.EndsWith(".key")) Interlocked.Increment(ref keys);
        if (!files.TryGetValue(path, out var body)) { context.Response.StatusCode = 404; return; }
        if (path == "/retry.ts" && Interlocked.Increment(ref retries) == 1)
        {
            context.Response.ContentLength = body.Length;
            await context.Response.Body.WriteAsync(body.AsMemory(0, 209));
            await context.Response.Body.FlushAsync();
            context.Abort();
            return;
        }
        if (context.Request.Headers.ContainsKey("Range")) Interlocked.Increment(ref ranges);
        var type = path.EndsWith(".m3u8") ? "application/vnd.apple.mpegurl" : "application/octet-stream";
        await Results.File(body, type, enableRangeProcessing: true).ExecuteAsync(context);
    });
    await app.StartAsync();
    var origin = app.Urls.First();
    string alternate = app.Urls.Single(url => url != origin);

    files["/master.m3u8"] = Encoding.UTF8.GetBytes("#EXTM3U\n" +
        "#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"a\",NAME=\"other\",DEFAULT=NO,URI=\"missing.m3u8\"\n" +
        "#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"a\",NAME=\"primary\",DEFAULT=YES,AUTOSELECT=YES,URI=\"audio/index.m3u8\"\n" +
        "#EXT-X-STREAM-INF:BANDWIDTH=100000,RESOLUTION=160x90\nmissing.m3u8\n" +
        "#EXT-X-STREAM-INF:BANDWIDTH=600000,CODECS=\"avc1.42E01E,mp4a.40.2\",AUDIO=\"a\"\nvideo/index.m3u8\n");
    void Playlist(string test, string segment, string tags = "", bool live = false) =>
        files["/" + test + ".m3u8"] = Encoding.UTF8.GetBytes("#EXTM3U\n#EXT-X-TARGETDURATION:3\n" +
            tags + "#EXTINF:3,\n" + segment + "\n" + (live ? "" : "#EXT-X-ENDLIST\n"));
    // If blocked media is ever requested, the test must fail even if the request gets a 404.
    Playlist("live", "blocked.ts", live: true);
    Playlist("sample-aes", "blocked.ts", "#EXT-X-KEY:METHOD=SAMPLE-AES,URI=\"blocked.key\"\n");
    Playlist("non-identity", "blocked.ts", "#EXT-X-KEY:METHOD=AES-128,URI=\"blocked.key\",KEYFORMAT=\"com.apple.streamingkeydelivery\"\n");
    Playlist("session", "blocked.ts", "#EXT-X-SESSION-KEY:METHOD=AES-128,URI=\"blocked.key\"\n");
    Playlist("license", "blocked.ts", "#EXT-X-KEY:METHOD=AES-128,URI=\"/license\"\n");
    Playlist("skd", "blocked.ts", "#EXT-X-KEY:METHOD=AES-128,URI=\"skd://test\"\n");
    files["/short.key"] = new byte[15];
    Playlist("short-key", "/aes-fixed/index0.ts", "#EXT-X-KEY:METHOD=AES-128,URI=\"short.key\"\n");
    Playlist("discontinuity", "blocked.ts", "#EXT-X-DISCONTINUITY\n");
    Playlist("cross-origin", alternate + "/blocked.ts");
    var first = files.Keys.First(key => key.StartsWith("/ts/") && key.EndsWith(".ts"));
    var allTs = files.Where(kv => kv.Key.StartsWith("/ts/") && kv.Key.EndsWith(".ts")).OrderBy(kv => kv.Key);
    files["/retry.ts"] = allTs.SelectMany(kv => kv.Value).ToArray();
    Playlist("retry", "retry.ts");
    Playlist("missing", "absent.ts", $"#EXTINF:1,\n{first}\n");
    Playlist("cancel", "stall.ts", $"#EXTINF:1,\n{first}\n");
    int Count(string playlist) => Encoding.UTF8.GetString(files["/" + playlist + "/index.m3u8"])
        .Split('\n').Count(line => line.StartsWith("#EXTINF:"));

    var failures = 0;
    foreach (string name in new[] { "ts", "fmp4", "ranges", "master", "redirect", "retry",
                                      "aes-fixed", "aes-sequence", "aes-map", "sample-aes", "non-identity",
                                      "session", "license", "skd", "short-key", "live", "discontinuity",
                                      "cross-origin", "missing", "cancel" })
    {
        bool encrypted = name.StartsWith("aes-");
        var path = encrypted || name is "ts" or "fmp4" or "ranges" ? name + "/index" : name;
        var output = Path.Combine(root, name + ".part");
        var request = new TransferRequest($"{origin}/{path}.m3u8", output, 4);
        bool success = encrypted || name is "ts" or "fmp4" or "ranges" or "master" or "redirect" or "retry";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        try
        {
            int denied = forbidden, previousRanges = ranges, previousKeys = keys;
            int completed = 0, total = 0;
            var task = HlsTransfer.RunAsync(request, _ => { }, deadline.Token,
                (done, count) => { completed = done; total = count; });
            if (success)
            {
                var result = await task;
                Require(result.SuggestedName.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) &&
                        result.Bytes == new FileInfo(output).Length, "Wrong filename or byte count");
                if (name == "retry") Require(retries == 2, "Expected one retry");
                int expected = name == "retry" ? 1 : name == "master" ? Count("video") + Count("audio") :
                    Count(name == "redirect" ? "ts" : name);
                Require(completed == total && total == expected, $"Unexpected segment progress {completed}/{total}");
                if (name == "ranges") Require(ranges - previousRanges == expected + 1, "Missing init or media ranges");
                await Media.Verify(output);
                if (encrypted)
                {
                    Require(keys - previousKeys >= (name == "aes-sequence" ? 2 : 1), "Missing key request");
                    var reference = Path.Combine(root, name == "aes-map" ? "fmp4.part" : "ts.part");
                    Require(File.ReadAllBytes(reference).AsSpan().SequenceEqual(File.ReadAllBytes(output)),
                            "Reconstructed MP4 differs from the clear reference");
                }
            }
            else if (name == "cancel")
            {
                await stalled.Task.WaitAsync(TimeSpan.FromSeconds(5));
                deadline.Cancel();
                try { await task.WaitAsync(TimeSpan.FromSeconds(4)); throw new Exception("Cancellation ignored"); }
                catch (OperationCanceledException) { }
            }
            else
            {
                try { await task; throw new Exception("Unexpectedly accepted unsupported source"); }
                catch (Exception e) when (e is InvalidDataException or IOException or HttpRequestException
                    or NotSupportedException or InvalidOperationException && !deadline.IsCancellationRequested)
                { Console.WriteLine($"  rejected: {e.Message}"); }
            }
            Require(forbidden == denied, "Fetched a blocked URL");
            if (name == "short-key") Require(keys > previousKeys, "Short key fixture was not exercised");
            Require(!Directory.EnumerateFiles(root).Any(p => p.StartsWith(output + ".", StringComparison.Ordinal)),
                    "Scratch files remain");
            Require(File.Exists(output) == success, "Incorrect output cleanup");
            Console.WriteLine($"PASS {name}");
        }
        catch (Exception ex)
        {
            failures++;
            Console.Error.WriteLine($"FAIL {name} {ex}");
        }
    }
    await app.StopAsync();
    return failures == 0 ? 0 : 1;
}

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidDataException(message);
}
