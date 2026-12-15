using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FlowGet.Core;

internal static partial class Bridge
{
    private static string ExtensionSource => Path.Combine(MacStorage.Resources, "Chrome");
    public static string ExtensionPath => Path.Combine(LocalData.Root, "Chrome");
    private static string Manifest => Path.Combine(MacStorage.Isolated
        ? LocalData.Root : Path.Combine(MacStorage.Support, "Google", "Chrome"), "NativeMessagingHosts", Host + ".json");

    // A named pipe on Unix is a Unix-domain socket. Keep sun_path well below
    // Darwin's limit even with long home names. Both ends use CurrentUserOnly.
    internal static string PipeName
    {
        get
        {
            var name = Path.Combine(LocalData.Root, "host.sock");
            if (Encoding.UTF8.GetByteCount(name) < 100) return name;
            string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(LocalData.Root)));
            return "/tmp/flowget-" + hash + ".sock";
        }
    }

    internal static IDisposable? TryAcquireInstance()
    {
        MacStorage.EnsurePrivateRoot();
        string path = Path.Combine(LocalData.Root, "instance.lock");
        try
        {
            // The OS drops the advisory lock when this handle closes, even after a crash.
            return new FileStream(path, new FileStreamOptions
            {
                Access = FileAccess.ReadWrite, Mode = FileMode.OpenOrCreate,
                Share = FileShare.None, UnixCreateMode = MacStorage.PrivateFile
            });
        }
        catch (IOException) when (File.Exists(path)) { return null; }
    }

    private static void InstallExtension(byte[] manifest)
    {
        if (Environment.ProcessPath is not string path || !Path.IsPathFullyQualified(path))
            throw new IOException("无法定位轻舟应用程序。");
        // Chrome can create metadata in an unpacked extension. Never point it
        // at files inside the signed app bundle.
        MacStorage.EnsurePrivateDirectory(ExtensionPath);
        foreach (var file in Directory.EnumerateFiles(ExtensionSource))
        {
            if (Path.GetExtension(file) is not (".js" or ".json" or ".css" or ".html" or ".png")) continue;
            MacStorage.WriteAtomic(Path.Combine(ExtensionPath, Path.GetFileName(file)), File.ReadAllBytes(file));
        }
        Directory.CreateDirectory(Path.GetDirectoryName(Manifest)!);
        MacStorage.WriteAtomic(Manifest, manifest);
    }

    public static bool Registered()
    {
        if (!File.Exists(Manifest)) return false;
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllBytes(Manifest));
            var obj = json.RootElement;
            return obj.GetProperty("name").GetString() == Host &&
                obj.GetProperty("type").GetString() == "stdio" &&
                obj.GetProperty("path").GetString() == Environment.ProcessPath &&
                obj.GetProperty("allowed_origins").GetArrayLength() == 1 &&
                obj.GetProperty("allowed_origins")[0].GetString() == Origin;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
            or InvalidOperationException or KeyNotFoundException) { return false; }
    }

    public static void Unregister()
    {
        if (!Registered()) return;
        File.Delete(Manifest);
        File.Delete(Stamp);
    }

    private static void LaunchDesktop()
    {
        string app = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", ".."));
        bool useLaunchServices = !MacStorage.Isolated && app.EndsWith(".app", StringComparison.OrdinalIgnoreCase)
            && File.Exists(Path.Combine(app, "Contents", "Info.plist"));
        // LaunchServices detaches the desktop from Chrome's short-lived host.
        // A test process instead inherits FLOWGET_TEST_ID and uses its own files.
        var settings = new ProcessStartInfo(useLaunchServices ? "/usr/bin/open" : Environment.ProcessPath!)
        {
            UseShellExecute = false, WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardInput = true, RedirectStandardOutput = true
        };
        if (useLaunchServices)
        {
            settings.ArgumentList.Add("-g");
            settings.ArgumentList.Add(app);
            settings.ArgumentList.Add("--args");
        }
        settings.ArgumentList.Add("--from-chrome");
        using var child = Process.Start(settings) ?? throw new IOException("无法启动轻舟下载。");
        child.StandardInput.Close();
        child.StandardOutput.Close();
    }
}
