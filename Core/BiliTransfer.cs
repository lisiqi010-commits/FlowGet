using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FlowGet.Core;

internal sealed record BiliPage(string Id, int Part, string Url);
internal sealed record BiliInfo(long Cid, string Name);
internal sealed record BiliStreams(string[] Video, string[] Audio, int Height);

// Only ordinary public submissions explicitly marked as downloadable by the site.
// Source addresses live in memory for this transfer only. Never import a user session.
internal static class BiliTransfer
{
    private const string Restricted = "该内容未开放公开下载，请在哔哩哔哩官方客户端查看可用的缓存选项。";
    private const string Protected = "视频受 DRM 或加密保护，请使用平台提供的播放或离线功能。";
    private static readonly HttpClient Api = new(new SocketsHttpHandler {
        UseCookies = false, AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.All,
        ConnectTimeout = TimeSpan.FromSeconds(10), PooledConnectionLifetime = TimeSpan.FromMinutes(4)
    }) { Timeout = TimeSpan.FromSeconds(20), MaxResponseContentBufferSize = 4 * 1024 * 1024 };
    private static readonly Regex PathPattern = new(@"^/video/((?:BV[0-9A-Za-z]{10})|(?:av[1-9][0-9]{0,18}))/?$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    internal static bool IsPage(string url) => TryParse(url) != null;
    internal static BiliPage ParsePage(string url) => TryParse(url) ?? throw new IOException("请使用 B 站普通投稿的 BV 或 av 视频页链接。");
    private static BiliPage? TryParse(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" || !uri.IsDefaultPort
            || uri.UserInfo.Length != 0 || uri.IdnHost is not ("www.bilibili.com" or "m.bilibili.com" or "bilibili.com"))
            return null;
        var m = PathPattern.Match(uri.AbsolutePath);
        if (!m.Success) return null;
        string raw = m.Groups[1].Value;
        string id = (raw.StartsWith("av",StringComparison.OrdinalIgnoreCase) ? "av" : "BV") + raw[2..];
        int part = 1;
        bool found = false;
        foreach (string kv in uri.Query.TrimStart('?').Split('&'))
        {
            if (!kv.StartsWith("p=", StringComparison.Ordinal)) continue;
            if (found || !int.TryParse(kv.AsSpan(2), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out part) || part is <= 0 or > 10000) return null;
            found = true;
        }
        return new(id, part, $"https://www.bilibili.com/video/{id}/" + (part == 1 ? "" : $"?p={part}"));
    }

    private static JsonElement Get(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key,out var item) ? item : default;
    private static long Int(JsonElement obj, string key, long fallback = 0) =>
        long.TryParse(Get(obj,key).ToString(), out var n) ? n : fallback;
    private static bool Set(JsonElement obj, string key)
    {
        var v = Get(obj,key);
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.Number => v.GetDouble() != 0,
            JsonValueKind.String => v.ToString().Trim().ToLowerInvariant() is not ("" or "0" or "false" or "none" or "clear"),
            JsonValueKind.Array => v.GetArrayLength() != 0,
            JsonValueKind.Object => v.EnumerateObject().Any(),
            _ => false
        };
    }
    private static JsonElement[] ArrayOf(JsonElement obj, string key) =>
        Get(obj,key) is { ValueKind: JsonValueKind.Array } a ? a.EnumerateArray().ToArray() : Array.Empty<JsonElement>();

    private static void Check(JsonElement item)
    {
        foreach (string key in new[] {"is_drm","isDrm","drm","drm_type","drmType","drm_tech_type","drm_info",
            "enc_info","encInfo","encryption","encrypted","is_encrypted","contentProtection","ContentProtection","pssh"})
            if (Set(item,key)) throw new IOException(Protected);
        foreach (string key in new[] {"is_upower_exclusive","is_upower_preview","is_chargeable_season","need_pay","is_pay",
            "pay","ugc_pay","ugc_pay_preview","arc_pay","is_preview","isPreview","is_stein_gate","redirect_url"})
            if (Set(item,key)) throw new IOException(Restricted);
    }

    private static JsonElement Data(JsonElement root)
    {
        var code = Int(root, "code", -1);
        if (code != 0)
            throw new IOException(code switch
            {
                -404 or 62002 => "投稿不存在或已下架，请检查链接。",
                -352 or -412 => "B 站暂时拒绝请求，请稍后再试。",
                -403 or -10403 or -101 => Restricted,
                _ => $"B 站无法提供公开播放信息（{code}），请检查视频页面。"
            });
        var data = Get(root, "data");
        if (data.ValueKind != JsonValueKind.Object) throw new IOException("未获取到公开的视频信息。");
        Check(data);
        return data;
    }

    internal static BiliInfo ReadInfo(JsonElement response, BiliPage page)
    {
        var data = Data(response);
        var rights = Get(data, "rights");
        Check(rights);
        if (Int(data, "state", -1) != 0 ||
            !(Int(rights,"download") == 1 || Get(rights,"download").ValueKind == JsonValueKind.True))
            throw new IOException(Restricted);
        var pages = ArrayOf(data, "pages");
        var part = pages.FirstOrDefault(item => Int(item, "page") == page.Part);
        var cid = Int(part, "cid");
        if (cid <= 0) throw new IOException($"找不到第 {page.Part} 分 P，请检查页面地址。");
        Check(part);
        var title = Get(data,"title").ToString().Trim();
        if (title.Length == 0) title = page.Id;
        if (pages.Length > 1) title = $"P{page.Part} · {title} · {Get(part,"part")}";
        return new(cid, title);
    }

    private static string[] MediaUrls(JsonElement track)
    {
        var urls = new[] { Get(track,"baseUrl").ToString(), Get(track,"base_url").ToString() }
            .Concat(ArrayOf(track,"backupUrl").Concat(ArrayOf(track,"backup_url")).Select(v => v.ToString()));
        return urls.Where(url => url.Length <= 24576 && Uri.TryCreate(url,UriKind.Absolute,out var u) &&
            u.Scheme == "https" && u.IsDefaultPort && u.UserInfo.Length == 0 && u.Fragment.Length == 0 &&
            (u.IdnHost.EndsWith(".bilivideo.com", StringComparison.OrdinalIgnoreCase) ||
             u.IdnHost.EndsWith(".bilivideo.cn", StringComparison.OrdinalIgnoreCase)))
            .Distinct(StringComparer.Ordinal).Take(3).ToArray();
    }

    internal static BiliStreams ReadStreams(JsonElement response)
    {
        var data = Data(response);
        var dash = Get(data, "dash");
        Check(dash);
        (string[] urls, int height) Select(bool audio)
        {
            var tracks = ArrayOf(dash, audio ? "audio" : "video");
            foreach (var track in tracks) Check(track);
            var options = tracks.Select(t => new
            {
                urls = MediaUrls(t),
                height = audio ? 0 : (int)Math.Clamp(Int(t,"height"),0,16384),
                bandwidth = Int(t,"bandwidth"),
                codec = Get(t,"codecs").ToString().ToLowerInvariant(),
                mime = (Get(t,"mimeType").ToString()+Get(t,"mime_type").ToString()).ToLowerInvariant()
            }).Where(t => t.urls.Length > 0 && (t.mime.Length == 0 || t.mime.StartsWith(audio ? "audio/mp4" : "video/mp4")) &&
                (audio ? t.codec.StartsWith("mp4a") : t.codec.StartsWith("avc") || t.codec.StartsWith("hev") ||
                    t.codec.StartsWith("hvc") || t.codec.StartsWith("av01")))
                .OrderByDescending(t => t.height).ThenByDescending(t => t.codec.StartsWith("avc"))
                .ThenByDescending(t => t.bandwidth).FirstOrDefault();
            if (options == null) throw new IOException(audio ? "没有可合并的公开音轨，未保存无声视频。" : "B 站没有提供可下载的公开画面，请使用官方播放页。");
            return (options.urls,options.height);
        }
        var video = Select(false);
        return new(video.urls,Select(true).urls,video.height);
    }

    private static async Task<JsonDocument> Query(string relative, Uri page, CancellationToken token)
    {
        using var msg = new HttpRequestMessage(HttpMethod.Get, "https://api.bilibili.com/x/" + relative);
        msg.Headers.Referrer = page;
        msg.Headers.UserAgent.ParseAdd("FlowGet/1.2");
        using var response = await Api.SendAsync(msg, token);
        if (!response.IsSuccessStatusCode)
            throw new IOException($"B 站暂未提供公开信息（HTTP {(int)response.StatusCode}），请稍后再试。");
        return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
    }

    internal static async Task<TransferResult> RunAsync(TransferRequest request, Action<TransferProgress> progress,
        CancellationToken token, Action<string,int,bool>? status = null)
    {
        var page = ParsePage(request.Url);
        var source = new Uri(page.Url);
        string id = page.Id.StartsWith("BV") ? "bvid="+page.Id : "aid="+page.Id[2..];
        string video = request.PartPath+".video", audio = request.PartPath+".audio";
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            using var metadata = await Query("web-interface/view?" + id,source,token);
            var info = ReadInfo(metadata.RootElement,page);
            using var play = await Query($"player/playurl?{id}&cid={info.Cid}&fnval=16",source,token);
            var streams = ReadStreams(play.RootElement);
            status?.Invoke(info.Name, streams.Height, false);
            var meters = new[] { new TransferProgress(0,null,0,false), new TransferProgress(0,null,0,false) };
            void Update(int index,TransferProgress p)
            {
                lock (meters)
                {
                    meters[index] = p;
                    progress(new(meters[0].Bytes + meters[1].Bytes, meters[0].Total + meters[1].Total,
                        meters[0].Connections + meters[1].Connections, false));
                }
            }

            async Task Fetch(int index, string[] urls, string path)
            {
                for (int i=0; i<urls.Length; i++)
                {
                    cancel.Token.ThrowIfCancellationRequested();
                    try
                    {
                        int threads = index == 0 ? Math.Clamp(request.Connections-1,1,4) : 1;
                        var track = new TransferRequest(urls[i], path, threads) { SourcePage = source };
                        var result = await HttpTransfer.RunAsync(track, p => Update(index,p),cancel.Token);
                        Update(index, new(result.Bytes,result.Bytes,0,false));
                        return;
                    }
                    catch (IOException ex) when (!cancel.IsCancellationRequested)
                    {
                        if (i + 1 == urls.Length || ex.Message.Contains("403") || ex.Message.Contains("401"))
                        {
                            cancel.Cancel();
                            throw new IOException("B 站音视频传输失败，请重新打开视频页面后重试。");
                        }
                    }
                    catch { cancel.Cancel(); throw; }
                }
            }
            if (request.Connections < 2)
            {
                await Fetch(0,streams.Video,video);
                await Fetch(1,streams.Audio,audio);
            }
            else await Task.WhenAll(Fetch(0,streams.Video,video), Fetch(1,streams.Audio,audio));
            token.ThrowIfCancellationRequested();
            status?.Invoke(info.Name,streams.Height,true);
            File.Delete(request.PartPath);
            await DashMux.RunAsync(video,audio,request.PartPath,token);
            return new(info.Name.Replace('/','_').Replace('\\','_')+".mp4",new FileInfo(request.PartPath).Length);
        }
        catch (JsonException) { throw new IOException("B 站未返回有效的视频信息，请稍后再试。"); }
        catch (HttpRequestException) { throw new IOException("无法连接 B 站，请检查网络后重试。"); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new IOException("B 站音视频请求中断，请稍后重试。"); }
        finally
        {
            foreach (var path in new[] {video,audio})
            foreach (var suffix in new[] {"",".json",".json.tmp"})
            {
                try { File.Delete(path+suffix); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}
