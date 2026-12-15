using FlowGet.Core;
using System.Diagnostics;
using System.Text.Json;

// Optional live smoke test with Blender Foundation's CC BY 3.0 sample.
if (args.Length != 1 || args[0] != "--public-sample") return 2;
var target = Path.Combine(Path.GetTempPath(), "flowget-bbb-" + Guid.NewGuid().ToString("N") + ".mp4");
var request = new TransferRequest("https://www.bilibili.com/video/BV1Fb4111732/",target,4);
long last = 0;
using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(4));
try
{
    var result = await BiliTransfer.RunAsync(request,p =>
    {
        if (Environment.TickCount64 > last)
        {
            Console.WriteLine($"Received {p.Bytes:N0} / {p.Total:N0}");
            last = Environment.TickCount64 + 5000;
        }
    }, deadline.Token,(name,h,mux) => Console.WriteLine($"{(mux?"muxing":"fetching")} {h}p {name}"));
    Console.WriteLine($"Saved {result.Bytes:N0} bytes");
    string bin = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Microsoft","WinGet","Links","ffprobe.exe");
    var start = new ProcessStartInfo(bin){ RedirectStandardOutput=true, UseShellExecute=false,CreateNoWindow=true };
    foreach (var s in new[]{"-v","error","-show_entries","stream=codec_type,codec_name,width,height,duration","-of","json",target})
        start.ArgumentList.Add(s);
    using var process = Process.Start(start)!;
    string text = await process.StandardOutput.ReadToEndAsync();
    await process.WaitForExitAsync(deadline.Token);
    if(process.ExitCode!=0) return 1;
    Console.WriteLine(text);
    using var doc = JsonDocument.Parse(text);
    foreach (var kind in new[] {"video","audio"})
    {
        var track=doc.RootElement.GetProperty("streams").EnumerateArray().Single(s=>s.GetProperty("codec_type").GetString()==kind);
        var duration=double.Parse(track.GetProperty("duration").GetString()!,System.Globalization.CultureInfo.InvariantCulture);
        if (duration < 590 || duration > 660) return 1;
    }
    Console.WriteLine("PASS both tracks. Big Buck Bunny (c) 2008 Blender Foundation / peach.blender.org, CC BY 3.0.");
    return 0;
}
catch(Exception e)
{
    Console.Error.WriteLine(e.Message);
    return 1;
}
finally { File.Delete(target); }
