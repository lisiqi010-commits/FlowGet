using FlowGet.Core;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

// Only generated inputs, kept in an isolated per-run directory.
var folder = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N")));
string FileAt(string name) => Path.Combine(folder.FullName, name);
var video = FileAt("视频.video");
var audio = FileAt("音频.audio");
var combined = FileAt("merged.part");
var output = FileAt("final.part");
var invalid = FileAt("bad.mp4");
var original = FileAt("original.mp4");
var rejected = FileAt("reject.part");
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
try
{
    await Tool("ffmpeg", "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=12:duration=3",
        "-f", "lavfi", "-i", "sine=frequency=500:sample_rate=48000:duration=3",
        "-c:v", "libx264", "-threads:v", "1", "-preset", "ultrafast", "-g", "12",
        "-c:a", "aac", "-b:a", "64k", original);
    foreach (var path in new[] { video, audio })
        await Tool("ffmpeg", "-i", original, "-map", path == audio ? "0:a" : "0:v",
            "-c", "copy", "-movflags", "+empty_moov+frag_keyframe+default_base_moof", "-f", "mp4", path);

    await DashMux.RunAsync(video, audio, combined, deadline.Token);
    await Verify(combined);
    await DashMux.RunAsync(original, null, output, deadline.Token);
    await Verify(output);
    Console.WriteLine("PASS separate fragmented tracks and single MP4");
    await Reject("missing audio", video, null);
    await Reject("URL input", "https://example.invalid/media", null);
    foreach (string marker in new[] { "pssh", "sinf", "tenc", "senc", "encv", "enca" })
    {
        var file = marker == "enca" ? audio : video;
        var data = await File.ReadAllBytesAsync(file);
        string target = marker switch { "enca" => "mp4a", "encv" => "avc1", "sinf" => "avcC", _ => "moof" };
        int offset = 60 + data.AsSpan(60).IndexOf(Encoding.ASCII.GetBytes(target));
        if (offset < 60) throw new Exception("Marker to replace not found");
        Encoding.ASCII.GetBytes(marker).CopyTo(data, offset);
        await File.WriteAllBytesAsync(invalid, data);
        await Reject(marker, file == audio ? video : invalid, file == audio ? invalid : audio, "DRM");
    }
    await File.WriteAllBytesAsync(invalid, (await File.ReadAllBytesAsync(video))[..100]);
    await Reject("truncated", invalid, audio);
    try
    {
        await DashMux.RunAsync(video, audio, rejected, new CancellationToken(true));
        throw new Exception("Did not cancel");
    }
    catch (OperationCanceledException) { }
    if (folder.EnumerateFiles("*.mux").Any() || File.Exists(rejected)) throw new Exception("Cancellation left a file");
    Console.WriteLine("PASS cancellation and cleanup");
}
finally
{
    foreach (var path in new[] { video, audio, combined, output, invalid, original, rejected }) File.Delete(path);
    folder.Delete();
}

async Task Reject(string name, string input, string? second, string? expected = null)
{
    try
    {
        await DashMux.RunAsync(input, second, rejected, deadline.Token);
        throw new Exception("Accepted invalid case " + name);
    }
    catch (IOException ex) when (expected == null || ex.Message.Contains(expected)) { }
    if (File.Exists(rejected) || File.Exists(rejected + ".mux")) throw new Exception("Left incomplete output");
    Console.WriteLine("PASS reject " + name);
}

async Task Verify(string path)
{
    using var doc = JsonDocument.Parse(await Tool("ffprobe", "-count_packets",
        "-show_entries", "stream=codec_name,nb_read_packets:format=duration", "-of", "json", path));
    var duration = double.Parse(doc.RootElement.GetProperty("format").GetProperty("duration").GetString()!, CultureInfo.InvariantCulture);
    var packets = doc.RootElement.GetProperty("streams").EnumerateArray().ToDictionary(
        stream => stream.GetProperty("codec_name").GetString()!, stream => int.Parse(stream.GetProperty("nb_read_packets").GetString()!));
    if (Math.Abs(duration - 3) > .1 || packets.GetValueOrDefault("h264") != 36 ||
        packets.GetValueOrDefault("aac") is < 139 or > 145) throw new Exception(doc.RootElement.ToString());
    Console.WriteLine($"{duration}s H264 packets {packets["h264"]} AAC packets {packets["aac"]}");
}

async Task<string> Tool(string name, params string[] args)
{
    string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Microsoft", "WinGet", "Links", name + ".exe");
    var start = new ProcessStartInfo(path) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
    foreach (var arg in new[] { "-v", "error" }.Concat(args)) start.ArgumentList.Add(arg);
    using var process = Process.Start(start) ?? throw new Exception("Cannot launch " + name);
    var result = process.StandardOutput.ReadToEndAsync();
    await process.WaitForExitAsync(deadline.Token);
    if (process.ExitCode != 0) throw new Exception($"{name} returned {process.ExitCode}");
    return await result;
}
