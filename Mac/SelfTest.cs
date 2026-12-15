using System.Net;
using System.Net.Sockets;
using System.Text;

namespace FlowGet.Mac;

// Local, disposable fixtures. Both test modes select an isolated data root before touching LocalData.
internal static class SelfTest
{
    public static async Task<int> Run()
    {
        if (!Path.GetFileName(LocalData.Root).StartsWith("test-")) throw new Exception("Unsafe test folder");
        Directory.CreateDirectory(LocalData.Root);
        Bridge.Register();
        if (!Bridge.Registered() || !File.Exists(Path.Combine(Bridge.ExtensionPath, "manifest.json")))
            throw new Exception("Invalid Chrome registration");
        Bridge.Unregister();
        if (Bridge.Registered()) throw new Exception("Native registration remained");
        Console.WriteLine("PASS isolated Chrome registration and removal");
        var state = new QueueData();
        Directory.CreateDirectory(state.Folder);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var http = new SampleDownload(timeout.Token);
        var job = new Job { Name = "轻舟测试.bin", Folder = state.Folder, Url = http.Url, State = Phase.Paused };
        state.Items.Add(job);
        LocalData.Write(state);
        if (Encoding.UTF8.GetString(File.ReadAllBytes(LocalData.StateFile)).Contains(http.Url) ||
            LocalData.Read().Items.Single().Url != http.Url) throw new Exception("Queue storage error");
        Console.WriteLine("PASS encrypted queue round trip");
        var result = await HttpTransfer.RunAsync(new TransferRequest(http.Url, job.Part, 1), _ => { }, timeout.Token);
        job.Suggested = job.Name;
        job.Name = LocalData.Finish(job, result);
        if (!File.ReadAllBytes(job.PathName).SequenceEqual(SampleDownload.Body))
            throw new Exception("Body mismatch");
        Console.WriteLine("PASS local download and file finalization");
        return 0;
    }
}

internal sealed class SampleDownload : IDisposable
{
    readonly TcpListener listener = new(IPAddress.Loopback, 0);
    public static readonly byte[] Body = Enumerable.Range(0, 131072).Select(n => (byte)(n * 17)).ToArray();
    public string Url { get; }

    public SampleDownload(CancellationToken token)
    {
        listener.Start();
        Url = "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port + "/test.bin";
        _ = Serve(token);
    }

    async Task Serve(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                using var socket = await listener.AcceptTcpClientAsync(token);
                using var stream = socket.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
                while (await reader.ReadLineAsync(token) is { Length: > 0 }) { }
                var header = $"HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: {Body.Length}\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(header), token);
                for (int i = 0; i < Body.Length; i += 8192)
                {
                    await stream.WriteAsync(Body.AsMemory(i,8192), token);
                    await Task.Delay(20, token);
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException) { }
    }

    public void Dispose() => listener.Stop();
}
