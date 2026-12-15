using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace FlowGet.Core;

internal static class MacStorage
{
    internal const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode PrivateDirectory = PrivateFile | UnixFileMode.UserExecute;
    internal static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    internal static readonly string Support = Path.Combine(Home, "Library", "Application Support");
    internal static bool Isolated => Path.GetFileName(LocalData.Root).StartsWith("test-", StringComparison.Ordinal);
    internal static string Resources => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Resources"));

    internal static void EnsurePrivateRoot()
    {
        if (!Path.IsPathFullyQualified(Home)) throw new IOException("无法定位当前用户的个人目录。");
        EnsurePrivateDirectory(LocalData.Root);
    }

    internal static void EnsurePrivateDirectory(string directory)
    {
        var info = Directory.CreateDirectory(directory, PrivateDirectory);
        if (info.LinkTarget != null) throw new IOException("轻舟数据目录不能是符号链接。");
        File.SetUnixFileMode(directory, PrivateDirectory);
    }

    internal static void WriteAtomic(string path, byte[] bytes, bool overwrite = true)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temporary, new FileStreamOptions
            {
                Access = FileAccess.Write, Mode = FileMode.CreateNew, Share = FileShare.None,
                UnixCreateMode = PrivateFile
            }))
            {
                output.Write(bytes);
                output.Flush(true);
            }
            File.Move(temporary, path, overwrite);
        }
        finally { File.Delete(temporary); }
    }

    private static AesGcm Cipher(bool create)
    {
        // This protects the queue under the current account's file permissions.
        // The key is local to that account and is never packaged with the app.
        string path = Path.Combine(LocalData.Root, "queue.key");
        if (!File.Exists(path) && create && !File.Exists(LocalData.StateFile))
        {
            var fresh = RandomNumberGenerator.GetBytes(32);
            try { WriteAtomic(path, fresh, false); }
            finally { CryptographicOperations.ZeroMemory(fresh); }
        }
        var keyFile = new FileInfo(path);
        if (keyFile.LinkTarget != null || !keyFile.Exists || keyFile.Length != 32)
            throw new InvalidDataException("本地下载记录的密钥已丢失或损坏，已保留原始记录。");
        File.SetUnixFileMode(path, PrivateFile);
        var key = File.ReadAllBytes(path);
        try { return new AesGcm(key, 16); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    // FGQ1 | 96-bit nonce | 128-bit authentication tag | ciphertext
    internal static byte[] Encrypt(byte[] plain)
    {
        var bytes = new byte[checked(32 + plain.Length)];
        using var cipher = Cipher(true);
        "FGQ1"u8.CopyTo(bytes);
        RandomNumberGenerator.Fill(bytes.AsSpan(4, 12));
        cipher.Encrypt(bytes.AsSpan(4, 12), plain, bytes.AsSpan(32), bytes.AsSpan(16, 16), bytes.AsSpan(0, 4));
        return bytes;
    }

    internal static byte[] Decrypt(byte[] bytes)
    {
        if (bytes.Length < 32 || !bytes.AsSpan(0, 4).SequenceEqual("FGQ1"u8))
            throw new InvalidDataException("无法识别下载记录的格式，已保留原始记录。");
        using var cipher = Cipher(false);
        var plain = new byte[bytes.Length - 32];
        cipher.Decrypt(bytes.AsSpan(4, 12), bytes.AsSpan(32), bytes.AsSpan(16, 16), plain, bytes.AsSpan(0, 4));
        return plain;
    }

    internal static string Filename(string value)
    {
        // Finder treats colons as path separators. Avoid invisible dot files.
        string name = value.Replace(':', '_').TrimStart('.', ' ');
        if (name.Length == 0) return "download.bin";
        if (Encoding.UTF8.GetByteCount(name) <= 235) return name;

        // Reserve space for duplicate suffixes and preserve complete Unicode scalars.
        string ext = Path.GetExtension(name);
        if (Encoding.UTF8.GetByteCount(ext) > 48) ext = "";
        int budget = 235 - Encoding.UTF8.GetByteCount(ext);
        int length = 0;
        foreach (var scalar in name.EnumerateRunes())
        {
            if (scalar.Utf8SequenceLength > budget) break;
            budget -= scalar.Utf8SequenceLength;
            length += scalar.Utf16SequenceLength;
        }
        return name[..length].TrimEnd('.', ' ') + ext;
    }

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "setxattr", SetLastError = true)]
    private static extern int SetAttribute([MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string attribute, byte[] bytes, nuint length, uint position, int flags);

    internal static void Quarantine(string path)
    {
        // Apply the internet-download flag to the temporary inode before publishing it.
        byte[] bytes = Encoding.ASCII.GetBytes($"0083;{DateTimeOffset.UtcNow.ToUnixTimeSeconds():x};FlowGet;{Guid.NewGuid():D}");
        const int noFollow = 1;
        if (SetAttribute(path, "com.apple.quarantine", bytes, (nuint)bytes.Length, 0, noFollow) != 0)
            throw new IOException($"无法为下载文件设置 macOS 隔离标记（{Marshal.GetLastPInvokeError()}），请改用本机下载目录。");
    }

    internal static string FFmpeg()
    {
        foreach (var path in new[] { Path.Combine(Resources, "tools", "ffmpeg"), "/opt/homebrew/bin/ffmpeg", "/usr/local/bin/ffmpeg" })
        {
            if (File.Exists(path) && (File.GetUnixFileMode(path) &
                (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0)
                return path;
        }
        throw new IOException("合并视频需要 FFmpeg。可在终端中通过 Homebrew 安装，命令为 brew install ffmpeg。");
    }
}
