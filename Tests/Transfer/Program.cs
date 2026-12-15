using FlowGet.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using System.Net;

// dotnet run --project Tests/Transfer
// No public network or user files are used. Each case gets a fresh destination.
var original = new byte[8 * 1024 * 1024 + 37];
var replacement = new byte[original.Length];
new Random(42).NextBytes(original);
new Random(43).NextBytes(replacement);

var builder = WebApplication.CreateBuilder();
builder.Logging.ClearProviders();
builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
await using var server = builder.Build();
var fixture = new TestFile(original);
server.Run(context => Volatile.Read(ref fixture).Serve(context));
await server.StartAsync();

var directory = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N")));
int failures = 0;
try
{
    foreach (string scenario in new[]
    {
        "parallel", "pause", "changed", "last-modified", "ignore-range", "range-disabled-later",
        "no-validator", "chunked", "disconnect", "busy", "redirect", "404", "html", "wrong-range",
        "stall", "bad-metadata", "empty"
    })
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var request = new TransferRequest($"{server.Urls.Single()}/{scenario}/file.bin",
            Path.Combine(directory.FullName, scenario + ".part"), 4);
        try
        {
            var current = new TestFile(scenario == "empty" ? Array.Empty<byte>() : original);
            Volatile.Write(ref fixture, current);
            if (scenario == "bad-metadata")
            {
                await File.WriteAllBytesAsync(request.PartPath, replacement);
                await File.WriteAllTextAsync(request.PartPath + ".json", "{");
            }
            if (scenario == "stall")
            {
                using var pause = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                var transfer = HttpTransfer.RunAsync(request, _ => { }, pause.Token);
                await current.Stalled.Task.WaitAsync(TimeSpan.FromSeconds(5));
                pause.Cancel();
                try
                {
                    await transfer.WaitAsync(TimeSpan.FromSeconds(3));
                    throw new InvalidDataException("Stalled request returned success");
                }
                catch (OperationCanceledException) when (!deadline.IsCancellationRequested) { }
                Console.WriteLine($"PASS {scenario}");
                continue;
            }
            if (scenario is "pause" or "changed")
            {
                current.Throttled = true;
                using var pause = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                try
                {
                    await HttpTransfer.RunAsync(request, progress =>
                    {
                        if (progress.Bytes >= 512 * 1024 && progress.Bytes < original.Length)
                            pause.Cancel();
                    }, pause.Token);
                    throw new InvalidDataException("Download finished despite pause");
                }
                catch (OperationCanceledException) when (pause.IsCancellationRequested && !deadline.IsCancellationRequested) { }
                Require(File.Exists(request.PartPath + ".json"), "Resume metadata missing");
                current = scenario == "changed" ? new TestFile(replacement, 2) : new TestFile(original);
                Volatile.Write(ref fixture, current);
            }

            TransferResult result;
            try
            {
                result = await HttpTransfer.RunAsync(request, _ => { }, deadline.Token);
            }
            catch (Exception e) when (scenario is "404" or "html" or "wrong-range"
                && e is HttpRequestException or IOException or InvalidOperationException or InvalidDataException
                && !deadline.IsCancellationRequested)
            {
                // Invalid Content-Range can either be rejected or recovered with a full GET.
                Console.WriteLine($"PASS {scenario} (rejected: {e.Message})");
                continue;
            }
            Require(scenario is not ("404" or "html"), "Error page accepted as a file");
            var content = await File.ReadAllBytesAsync(request.PartPath);
            Require(result.Bytes == current.Bytes.Length && content.AsSpan().SequenceEqual(current.Bytes),
                "Returned bytes differ from source");
            if (scenario is "parallel" or "last-modified")
                Require(current.Peak > 1 && current.Peak <= request.Connections, $"Concurrent ranges: {current.Peak}");
            if (scenario == "pause")
                Require(current.Requested > 0 && current.Requested < original.Length, "Restarted from scratch");
            if (scenario is "range-disabled-later" or "wrong-range" or "no-validator")
                Require(current.FullDownload, "Missing fallback to a complete request");
            if (scenario is "disconnect" or "busy")
                Require(current.Faulted, "Fault injection was not exercised");
            if (scenario == "redirect")
                Require(result.SuggestedName == "测试包.zip", $"Unexpected name: {result.SuggestedName}");
            Console.WriteLine($"PASS {scenario}");
        }
        catch (Exception ex)
        {
            failures++;
            Console.Error.WriteLine($"FAIL {scenario} {ex}");
        }
    }
}
finally
{
    await server.StopAsync();
    foreach (var file in directory.EnumerateFiles()) file.Delete();
    directory.Delete();
}
return failures == 0 ? 0 : 1;

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidDataException(message);
}
