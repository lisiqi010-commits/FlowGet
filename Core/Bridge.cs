using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
#if !FLOWGET_MAC
using Microsoft.Win32;
#endif

namespace FlowGet.Core;

internal record Request(string type, string? url = null, string? filename = null, bool automatic = false, long size = -1,
    long expiresAt = 0, bool video = false, bool hls = false);
internal record Reply(bool ok, string? error = null);

internal static partial class Bridge
{
    private const string Host = "com.flowget.bridge";
    internal const string Origin = "chrome-extension://lbflpgcmdfbicidccodbanjedapdiaab/";
    internal static string Stamp => Path.Combine(LocalData.Root, "chrome-connected");
#if !FLOWGET_MAC
    private const string RegistryPath = @"Software\Google\Chrome\NativeMessagingHosts\" + Host;
    public static string ExtensionPath => Path.Combine(AppContext.BaseDirectory, "Chrome");
    private static string ExtensionSource => ExtensionPath;
    private static string Manifest => Path.Combine(LocalData.Root, Host + ".json");
    internal static string PipeName => "FlowGet-" + WindowsIdentity.GetCurrent().User!.Value + "-" + Path.GetFileName(LocalData.Root);
#endif

    private static void PrepareRoot()
    {
#if FLOWGET_MAC
        MacStorage.EnsurePrivateRoot();
#else
        Directory.CreateDirectory(LocalData.Root);
#endif
    }

    public static void Register()
    {
        PrepareRoot();
        using var json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(ExtensionSource, "manifest.json")));
        var key = Convert.FromBase64String(json.RootElement.GetProperty("key").GetString()!);
        var hex = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(key))[..32];
        var id = new string(hex.Select(c => (char)('a' + Convert.ToInt32(c.ToString(), 16))).ToArray());
        if (Origin != $"chrome-extension://{id}/") throw new InvalidDataException("扩展标识不匹配，请检查 Chrome 文件夹");
        var registration = new
        {
            name = Host, description = "FlowGet Chrome Bridge", path = Environment.ProcessPath,
            type = "stdio", allowed_origins = new[] { Origin }
        };
#if FLOWGET_MAC
        InstallExtension(JsonSerializer.SerializeToUtf8Bytes(registration));
    }
#else
        File.WriteAllBytes(Manifest, JsonSerializer.SerializeToUtf8Bytes(registration));
        using var registry = Registry.CurrentUser.CreateSubKey(RegistryPath);
        registry.SetValue("", Manifest, RegistryValueKind.String);
    }

    public static bool Registered()
    {
        using var registry = Registry.CurrentUser.OpenSubKey(RegistryPath);
        return (registry?.GetValue("") as string) == Manifest && File.Exists(Manifest);
    }

    public static void Unregister()
    {
        if (!Registered()) return;
        Registry.CurrentUser.DeleteSubKey(RegistryPath, false);
        File.Delete(Manifest);
        File.Delete(Stamp);
    }
#endif

    private static async Task<T> Read<T>(Stream stream, CancellationToken token) where T:class
    {
        async Task Fill(byte[] buf)
        {
            int received = 0;
            while (received < buf.Length)
            {
                int n = await stream.ReadAsync(buf.AsMemory(received), token).ConfigureAwait(false);
                if (n == 0) throw new EndOfStreamException();
                received += n;
            }
        }
        var bytes = new byte[4];
        await Fill(bytes).ConfigureAwait(false);
        int size = BitConverter.ToInt32(bytes, 0);
        if (size is <= 0 or > 196608) throw new InvalidDataException();
        var body = new byte[size];
        await Fill(body).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(body) ?? throw new InvalidDataException();
    }

    private static async Task Send(Stream stream, object message, CancellationToken token)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(message);
        await stream.WriteAsync(BitConverter.GetBytes(body.Length), token).ConfigureAwait(false);
        await stream.WriteAsync(body, token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
    }

    public static async Task<int> NativeHost(string origin)
    {
        using var limit = new CancellationTokenSource(14000);
        Reply reply;
        try
        {
            if (origin != Origin) return 2;
            var request = await Read<Request>(Console.OpenStandardInput(), limit.Token);
            PrepareRoot();
            if (request.type == "ping")
                reply = new(true);
            else if (request.type == "download" && LocalData.IsLink(request.url))
                reply = await Forward(request, true, limit.Token);
            else reply = new(false, "只支持 HTTP 和 HTTPS 下载链接");
            if (reply.ok)
            {
                try { File.WriteAllText(Stamp, DateTime.UtcNow.ToString("O")); }
                catch (IOException) { }
            }
        }
        catch { reply = new(false, "轻舟未响应，请启动轻舟后重试"); }
        try { await Send(Console.OpenStandardOutput(), reply, CancellationToken.None); }
        catch { return 3; }
        return 0;
    }

    public static async Task<Reply> Forward(Request request, bool launch, CancellationToken token)
    {
        using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
        try { await pipe.ConnectAsync(launch ? 200 : 2200, token); }
        catch (TimeoutException) when (launch)
        {
#if FLOWGET_MAC
            LaunchDesktop();
#else
            using var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--from-chrome")
            {
                WorkingDirectory = AppContext.BaseDirectory, UseShellExecute = false,
                CreateNoWindow = true
            });
#endif
            await pipe.ConnectAsync(5500, token);
        }
        await Send(pipe, request, token);
        return await Read<Reply>(pipe, token);
    }

    internal static async Task Listen(Func<Request,Task<Reply>> handle, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try { await pipe.WaitForConnectionAsync(token).ConfigureAwait(false); }
            catch (OperationCanceledException) { pipe.Dispose(); break; }
            _ = Respond(pipe, handle, token);
        }
    }

    static async Task Respond(NamedPipeServerStream pipe, Func<Request,Task<Reply>> handle, CancellationToken token)
    {
        using (pipe)
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            limit.CancelAfter(13500);
            try
            {
                var request = await Read<Request>(pipe, limit.Token);
                var answer = await handle(request);
                await Send(pipe, answer, limit.Token);
            }
#if FLOWGET_MAC
            catch (Exception ex) when (MacStorage.Isolated) { Console.Error.WriteLine(ex); }
#endif
            catch (Exception) { /* The caller may have timed out or closed Chrome. */ }
        }
    }
}
