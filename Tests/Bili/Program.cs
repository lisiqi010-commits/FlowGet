using FlowGet.Core;
using System.Text.Json;
using System.Text.Json.Nodes;

// dotnet run --project Tests/Bili -c Release
// Parser tests only. All URLs and JSON are inert fixtures, never fetched.
const string bv = "BV1Fb4111732";
const string site = "https://www.bilibili.com/video/";
const string primary = "https://s1.bilivideo.com/video.m4s?token=test";
const string backup = "https://s2.bilivideo.cn/backup.m4s";
const string sound = "https://s3.bilivideo.com/audio.m4s";
int passed = 0, failed = 0;

void Test(string name, Action test)
{
    try { test(); passed++; Console.WriteLine("PASS " + name); }
    catch (Exception ex) { failed++; Console.Error.WriteLine($"FAIL {name}: {ex}"); }
}

static void Require(bool condition)
{
    if (!condition) throw new Exception("Unexpected parser result");
}

static void Reject(Action parse)
{
    try { parse(); }
    catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException
        or FormatException or NotSupportedException) { return; }
    throw new Exception("Accepted invalid or restricted data");
}

foreach (var (link, id, part) in new[]
{
    (site + bv + "/", bv, 1),
    ("https://bilibili.com/video/av123456", "av123456", 1),
    ("https://m.bilibili.com/video/" + bv + "?from=search&p=2&spm_id_from=test#reply", bv, 2),
    (site + "av999/?p=3&track=1", "av999", 3)
})
{
    Test("page " + link, () =>
    {
        Require(BiliTransfer.IsPage(link));
        var page = BiliTransfer.ParsePage(link);
        Require(page.Id == id && page.Part == part &&
            page.Url == site + id + "/" + (part == 1 ? "" : "?p=" + part));
    });
}

foreach (string link in new[] {
    "https://www.bilibili.com.example.org/video/" + bv, "https://other.bilibili.com/video/" + bv,
    "https://user:pw@www.bilibili.com/video/" + bv, "https://www.bilibili.com:1234/video/" + bv,
    "https://www.bilibili.com/bangumi/play/ep123", "http://www.bilibili.com/video/" + bv,
    site + "BV", site + "avABC", site + bv + "/other", site + bv + "/?p=0"
})
    Test("reject page " + link, () => Require(!BiliTransfer.IsPage(link)));

static JsonObject Info() => JsonSerializer.SerializeToNode(new
{
    code = 0, data = new
    {
        state = 0, title = "测试视频", rights = new { download = 1, pay = 0 },
        pages = new[] { new { cid = 123L, page = 1, part = "上集" }, new { cid = 5000000000L, page = 2, part = "下集" } }
    }
})!.AsObject();

Test("select requested page with 64-bit cid", () =>
{
    var page = BiliTransfer.ParsePage(site + bv + "/?p=2");
    var info = BiliTransfer.ReadInfo(JsonSerializer.SerializeToElement(Info()), page);
    Require(info.Cid == 5000000000L && info.Name.Contains("测试视频"));
});

void InvalidInfo(string name, Action<JsonObject> change, int part = 1) => Test("reject info " + name, () =>
{
    var response = Info();
    change(response);
    var page = BiliTransfer.ParsePage(site + bv + "/?p=" + part);
    Reject(() => BiliTransfer.ReadInfo(JsonSerializer.SerializeToElement(response), page));
});

InvalidInfo("error", r => r["code"] = -404);
InvalidInfo("unavailable", r => r["data"]!["state"] = -1);
InvalidInfo("missing state", r => r["data"]!.AsObject().Remove("state"));
InvalidInfo("invalid state", r => r["data"]!["state"] = "unknown");
InvalidInfo("no download permission", r => r["data"]!["rights"]!["download"] = 0);
InvalidInfo("negative download flag", r => r["data"]!["rights"]!["download"] = -1);
InvalidInfo("unexpected download flag", r => r["data"]!["rights"]!["download"] = "denied");
InvalidInfo("missing rights", r => r["data"]!.AsObject().Remove("rights"));
InvalidInfo("paid", r => r["data"]!["rights"]!["pay"] = 1);
InvalidInfo("exclusive", r => r["data"]!["is_upower_exclusive"] = true);
InvalidInfo("exclusive rights", r => r["data"]!["rights"]!["is_upower_exclusive"] = 1);
InvalidInfo("DRM", r => r["data"]!["is_drm"] = true);
InvalidInfo("missing part", _ => { }, 3);

static JsonObject Streams() => JsonSerializer.SerializeToNode(new
{
    code = 0, data = new
    {
        dash = new
        {
            video = new object[]
            {
                new { id = 80, mimeType = "video/mp4", height = 1080, codecs = "avc1.640028", bandwidth = 900000,
                      baseUrl = primary, backupUrl = new[] { backup, "https://cdn.example.org/ignored" } }
            },
            audio = new[] { new { id = 30280, mimeType = "audio/mp4", codecs = "mp4a.40.2", bandwidth = 192000, base_url = sound } }
        }
    }
})!.AsObject();
static JsonNode Video(JsonObject r) => r["data"]!["dash"]!["video"]![0]!;

Test("highest resolution, AVC and AAC, trusted backups only", () =>
{
    var response = Streams();
    var dash = response["data"]!["dash"]!;
    var videos = dash["video"]!.AsArray();
    videos.Insert(0, JsonSerializer.SerializeToNode(new { id = 64, height = 720, codecs = "avc1.64001F",
        bandwidth = 2400000, mimeType = "video/mp4", baseUrl = "https://s1.bilivideo.com/low" }));
    videos.Insert(0, JsonSerializer.SerializeToNode(new { id = 80, height = 1080, codecs = "hev1.1.6.L120.90",
        bandwidth = 2200000, mimeType = "video/mp4", baseUrl = "https://s1.bilivideo.com/hevc" }));
    dash["audio"]!.AsArray().Insert(0, JsonSerializer.SerializeToNode(new { id = 30250, bandwidth = 400000,
        codecs = "ec-3", mimeType = "audio/mp4", baseUrl = "https://s3.bilivideo.com/ac3" }));
    var streams = BiliTransfer.ReadStreams(JsonSerializer.SerializeToElement(response));
    Require(streams.Height == 1080 && streams.Video.SequenceEqual(new[] { primary, backup }) &&
            streams.Audio.First() == sound);
    // Resolution takes priority over codec when the HEVC rendition is larger.
    videos[0]!["height"] = 2160;
    var higher = BiliTransfer.ReadStreams(JsonSerializer.SerializeToElement(response));
    Require(higher.Height == 2160 && higher.Video.First() == "https://s1.bilivideo.com/hevc");
});

void InvalidStreams(string name, Action<JsonObject> change) => Test("reject streams " + name, () =>
{
    var response = Streams();
    change(response);
    Reject(() => BiliTransfer.ReadStreams(JsonSerializer.SerializeToElement(response)));
});

InvalidStreams("error", r => r["code"] = -403);
InvalidStreams("DRM", r => r["data"]!["is_drm"] = true);
InvalidStreams("encrypted track", r => Video(r)["enc_info"] = new JsonObject { ["kid"] = "test" });
InvalidStreams("encrypted audio", r => r["data"]!["dash"]!["audio"]![0]!["is_drm"] = true);
InvalidStreams("missing audio", r => r["data"]!["dash"]!["audio"] = new JsonArray());
foreach (string url in new[] { "http://s1.bilivideo.com/a", "https://s1.bilivideo.cn.example.org/a",
    "https://notbilivideo.com/a", "https://account@s1.bilivideo.cn/a", "https://127.0.0.1/a" })
    InvalidStreams(url, r => { Video(r)["baseUrl"] = url; Video(r)["backupUrl"] = new JsonArray(); });

Console.WriteLine($"{passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;
