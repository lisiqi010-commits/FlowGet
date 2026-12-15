// node --test Tests/Chrome/worker.test.mjs
import { test, beforeEach } from "node:test";
import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { readFileSync } from "node:fs";

function event() {
  let listener;
  return { addListener: fn => { listener = fn; }, fire: (...args) => listener(...args) };
}

const noop = async () => {};
const ok = async () => ({ ok: true });
let item, setting, calls, messages, native, last, menu, cancel, pause;
beforeEach(() => {
  item = {
    id: 14, url: "https://example.org/file", finalUrl: "https://cdn.example.org/data.zip?key=value#fragment",
    filename: "C:\\Downloads\\样本.zip", state: "in_progress", incognito: false,
    paused: false, danger: "safe", mime: "application/zip", totalBytes: 512
  };
  calls = [];
  messages = [];
  last = null;
  setting = {};
  native = ok;
  pause = () => { item.paused = true; };
  cancel = () => { item.state = "interrupted"; };
});

globalThis.chrome = {
  tabs: { onUpdated: event(), onRemoved: event() },
  permissions: { contains: async () => false, onAdded: event(), onRemoved: event() },
  webRequest: { onHeadersReceived: event() },
  downloads: {
    onCreated: event(), onDeterminingFilename: event(),
    search: async ({ id }) => id === item.id ? [{ ...item }] : [],
    pause: async () => { calls.push("pause"); pause(); },
    resume: async () => { calls.push("resume"); item.paused = false; },
    cancel: async () => { calls.push("cancel"); cancel(); }
  },
  storage: {
    local: { get: async defaults => ({ ...defaults, ...setting }) },
    session: { set: async data => { last = data.last.text; } }
  },
  contextMenus: { onClicked: event(), removeAll: noop, create: props => { menu = props; } },
  runtime: {
    onInstalled: event(), onMessage: event(), getURL: name => "chrome-extension://test/" + name,
    sendNativeMessage: async (host, request) => {
      messages.push([host, request]);
      calls.push(request.type);
      return native();
    }
  },
  notifications: { create: async () => { calls.push("notification"); } },
  action: { setBadgeText: noop, setBadgeBackgroundColor: noop }
};
await import("../../Chrome/worker.js");
const start = () => chrome.downloads.onCreated.fire({ ...item });
const suggest = name => chrome.downloads.onDeterminingFilename.fire(
  { ...item, filename: name }, () => { calls.push("suggest"); }
);

test("manifest key matches native host origin; no permanent website permissions or content scripts", () => {
  const manifest = JSON.parse(readFileSync(new URL("../../Chrome/manifest.json", import.meta.url)));
  const id = createHash("sha256").update(Buffer.from(manifest.key, "base64")).digest("hex")
    .slice(0, 32).replace(/./g, c => String.fromCharCode(97 + parseInt(c, 16)));
  assert.equal(id, "lbflpgcmdfbicidccodbanjedapdiaab");
  assert.equal(manifest.host_permissions, undefined);
  assert.equal(manifest.content_scripts, undefined);
  assert.deepEqual(manifest.optional_host_permissions, ["http://*/*", "https://*/*"]);
  assert.equal(manifest.permissions.includes("cookies"), false);
  assert.equal(manifest.incognito, "not_allowed");
});

test("only a popup selection sends the typed video message, with desktop errors returned", async () => {
  const msg = { type: "selected-video", format: "HLS", url: "https://video.example/master.m3u8", title: "示例:视频?" };
  assert.equal(chrome.runtime.onMessage.fire(msg, { url: "https://evil.example/" }), undefined);
  assert.equal(messages.length, 0);
  native = async () => ({ ok: false, error: "已有该任务" });
  const response = await new Promise(resolve => chrome.runtime.onMessage.fire(msg, { url: chrome.runtime.getURL("popup.html") }, resolve));
  assert.deepEqual(response, { ok: false, error: "已有该任务" });
  const {expiresAt, ...request} = messages[0][1];
  assert.deepEqual(request, { type: "download", url: msg.url, automatic: false, video: true, hls: true,
    filename: "示例 视频.mp4", size: -1 });
});

test("Bilibili link menu sends a normalized video page only for ordinary submissions", async () => {
  const select = (linkUrl, incognito = false) =>
    chrome.contextMenus.onClicked.fire({ menuItemId: "flowget-link", linkUrl }, { incognito });
  await select("https://www.bilibili.com/bangumi/play/ep123");
  await select("https://www.bilibili.com/video/av123/?p=10001");
  await select("https://www.bilibili.com/video/av123/", true);
  assert.equal(messages.length, 0);
  await select("https://m.bilibili.com/video/bv1xA411Y7wb?p=3&tracking=x#foo");
  assert.equal(messages.length, 1);
  const [, sent] = messages[0];
  assert.equal(sent.url, "https://www.bilibili.com/video/BV1xA411Y7wb/?p=3");
  assert.ok(sent.video && !sent.hls && !sent.automatic);
});

test("Bilibili pages preserve a single public page and its active part, not tracking or raw streams", async () => {
  const { pagePolicy, filenameFor, classify } = await import("../../Chrome/media.js");
  const frame = { frameId: 0, result: {
    biliUrl: "https://m.bilibili.com/video/BV1xA411Y7wb?p=2&tracking=secret#ignored",
    title: "样本:教程_哔哩哔哩_bilibili", items: [{url: "https://source.example/track.m4s"}]
  } };
  const { video } = pagePolicy([frame]);
  assert.equal(filenameFor(video), "P2 · 样本 教程.mp4");
  assert.equal(video.url, "https://www.bilibili.com/video/BV1xA411Y7wb/?p=2");
  frame.result.biliUrl = "https://bilibili.com/video/av12345/?spm_id_from=x";
  assert.equal(pagePolicy([frame]).video.url, "https://www.bilibili.com/video/av12345/");
  frame.result.biliUrl = "https://www.bilibili.com/video/av12345/?p=3";
  assert.equal(pagePolicy([frame]).video.part, "3");
  assert.equal(classify({ url: "https://cdn.bilivideo.com/public/sample.mp4" }), null);
  const reply = await new Promise(resolve => chrome.runtime.onMessage.fire({
    type: "selected-video", title: video.title, format: video.format, url: video.url
  }, {url: chrome.runtime.getURL("popup.html")}, resolve));
  assert.ok(reply.ok);
  const {expiresAt, ...sent} = messages[0][1];
  assert.deepEqual(sent, {type:"download", url:video.url, filename:"P2 · 样本 教程.mp4",
    video:true, hls:false, automatic:false, size:-1});
});

test("fake Bilibili hosts, private URLs, invalid IDs and paid formats cannot be sent as a Bilibili selection", async () => {
  const { biliVideo, pagePolicy } = await import("../../Chrome/media.js");
  for (const url of ["https://www.bilibili.com.evil.example/video/av12345/", "https://evilibili.com/video/av12345/",
    "https://example@www.bilibili.com/video/av123/", "https://www.bilibili.com/video/av123/?p=-1",
    "https://www.bilibili.com/video/av123/?p=1&p=2", "https://www.bilibili.com/video/BV123/",
    "https://www.bilibili.com/bangumi/play/ep123", "https://www.bilibili.com/cheese/play/ep123"]) {
    assert.equal(biliVideo(url), null);
    const reply = await new Promise(resolve => chrome.runtime.onMessage.fire({
      type: "selected-video", title: "测试", format: "B站视频", url
    }, {url: chrome.runtime.getURL("popup.html")}, resolve));
    assert.equal(reply.ok, false);
  }
  assert.equal(messages.length, 0);
  for (const path of ["bangumi/play/ep123", "cheese/play/ep123"]) {
    const policy = pagePolicy([{ frameId: 0, result: { biliUrl: "https://www.bilibili.com/" + path } }]);
    assert.equal(policy.official, true);
    assert.equal(policy.video, undefined);
    assert.match(policy.blocked, /官方客户端/);
  }
});

test("protected media takes precedence over any candidate, including Bilibili and other frames", async () => {
  const { pageVideos, pagePolicy } = await import("../../Chrome/media.js");
  const { runInNewContext } = await import("node:vm");
  for (const host of ["www.bilibili.com", "example.org"]) {
    const doc = { title: "视频", querySelectorAll: () => [{ mediaKeys: {}, getAttribute: () => null }] };
    const result = runInNewContext("(" + pageVideos.toString() + ")()", {
      document:doc, location: {hostname:host, href:"https://" + host + "/video/av123/"},
      performance: { getEntriesByType: () => assert.fail("protected players must not yield resource entries") }
    });
    assert.equal(result.protectedPlayback, true);
    assert.equal(result.items.length, 0);
    const policy = pagePolicy([{frameId:0, result}]);
    assert.match(policy.blocked, /DRM/);
    assert.equal(policy.official, host === "www.bilibili.com");
    assert.equal(policy.video, undefined);
    const embedded = pagePolicy([{ frameId:0, result: { items:[{url:"https://example.org/movie.mp4"}] } },
      {frameId:1, result}]);
    assert.match(embedded.blocked, /DRM/);
  }
});

test("page discovery ignores fragments, inline blobs, ads, active content and credentials", async () => {
  const { classify, ranked, filenameFor } = await import("../../Chrome/media.js");
  for (const path of ["a.m4s", "ad/sample.mp4", "foo.ts", "x.mpd", "init.mp4", "segment003.mp4",
    "foo.mp4?range=1-3", "foo.mp4?bytestart=12", "cmd.exe", "live/live.m3u8"]) {
    assert.equal(classify({ url: "https://host.example/" + path, mime: "video/mp4" }), null, path);
  }
  for (const url of ["blob:https://example.org/video.mp4", "https://account:pw@host.example/v.mp4"])
    assert.equal(classify({ url }), null);
  const url = "https://host.example/episode-1080p.mp4?signature=key";
  const items = ranked([classify({url, size: 1000}), classify({url: url + "#t=12", score: 4}),
    classify({url: "https://host.example/demo.webm", score: 2, title: "CON"})]);
  assert.equal(items.length, 2);
  assert.equal(items[0].url, url);
  assert.equal(items[0].height, 1080);
  assert.equal(items[0].size, 1000);
  assert.equal(filenameFor(items[1]), "网页视频.webm");
});

test("extensionless loaded media is recognized; declared type wins and duplicate titles get distinct names", async () => {
  const { classify, ranked, labelVideos, filenameFor } = await import("../../Chrome/media.js");
  const base = {url: "https://media.example/show/clip", title: "节目", score: 5};
  assert.equal(classify(base), null);
  const loaded = classify({...base, loaded: true});
  assert.equal(loaded.format, "MP4");
  const videos = labelVideos(ranked([loaded, classify({...base, score: 2, mime: "video/webm"}),
    classify({...base, url: "https://media.example/show/preview.webm"})]));
  assert.equal(videos[0].format, "WebM");
  assert.match(filenameFor(videos[0]), /clip.*\.webm$/);
  assert.match(filenameFor(videos[1]), /preview.*\.webm$/);
});

test("network candidates require an opt-in, deduplicate per tab, clear on navigation and revocation", async () => {
  const session = {};
  const before = chrome.storage.session;
  chrome.storage.session = {
    get: async () => structuredClone(session),
    set: async value => Object.assign(session, value),
    remove: async key => { delete session[key]; }
  };
  const fire = (tabId, url, type = "video/mp4") => chrome.webRequest.onHeadersReceived.fire({
    tabId, url, method: "GET", statusCode: 206,
    responseHeaders: [{name:"Content-Type", value:type}, {name:"Content-Range", value:"bytes 0-12/4567"}]
  });
  const settle = () => new Promise(resolve => setImmediate(resolve));
  const url = "https://example.org/video";
  fire(10, url);
  await settle();
  assert.deepEqual(session, {});
  chrome.permissions.contains = async () => true;
  await chrome.permissions.onAdded.fire();
  fire(10, url);
  fire(10, url);
  fire(10, "https://example.org/user", "application/json");
  fire(11, "https://example.org/other.mp4");
  await settle();
  assert.equal(session.mediaByTab[10].items.length, 1);
  assert.equal(session.mediaByTab[10].items[0].size, 4567);
  assert.equal(session.mediaByTab[11].items.length, 1);
  await chrome.tabs.onUpdated.fire(10, {status:"loading"});
  assert.equal(session.mediaByTab[10], undefined);
  chrome.permissions.contains = async () => false;
  await chrome.permissions.onRemoved.fire();
  assert.deepEqual(session, {});
  assert.equal(messages.length, 0);
  chrome.storage.session = before;
});

test("install pings desktop and registers link menu", async () => {
  await chrome.runtime.onInstalled.fire();
  assert.deepEqual(messages, [["com.flowget.bridge", { type: "ping" }]]);
  assert.deepEqual(menu.contexts, ["link"]);
});

test("acceptance cancels only after pause and exact desktop confirmation", async () => {
  const startTime = Date.now();
  await start();
  assert.deepEqual(calls, ["pause", "download", "cancel"]);
  const [[host, { expiresAt, ...request }]] = messages;
  assert.equal(host, "com.flowget.bridge");
  assert.ok(expiresAt >= startTime + 11500 && expiresAt <= Date.now() + 11500);
  assert.deepEqual(request, {
    type: "download", automatic: true, filename: "样本.zip", size: 512,
    url: "https://cdn.example.org/data.zip?key=value"
  });
  assert.ok(!last.includes("key"));
});

test("Chrome may provide filename only after creation; each ID is handled once", async () => {
  item.filename = "";
  item.totalBytes = undefined;
  const first = start();
  start();
  assert.equal(suggest("other.zip"), true);
  await first;
  assert.deepEqual(calls, ["pause", "download", "cancel", "suggest"]);
  assert.equal(messages[0][1].filename, "other.zip");
  assert.equal(messages[0][1].size, -1);
});

for (const [name, response] of [
  ["native host missing", async () => { throw Error("not found"); }],
  ["desktop refused", async () => ({ ok: false })],
  ["malformed response", async () => ({ ok: "true" })],
  ["empty response", async () => null]
]) {
  test(name + " resumes Chrome", async () => {
    native = response;
    const done = start();
    suggest("test.zip");
    await done;
    assert.deepEqual(calls, ["pause", "download", "resume", "suggest"]);
    assert.equal(item.paused, false);
  });
}

test("no reply resumes Chrome after 15 s", async () => {
  native = () => new Promise(() => {});
  const original = globalThis.setTimeout;
  let timeout;
  globalThis.setTimeout = (fn, ms) => { timeout = ms; return original(fn, 0); };
  try { await start(); } finally { globalThis.setTimeout = original; }
  assert.equal(timeout, 15000);
  assert.deepEqual(calls, ["pause", "download", "resume"]);
});

test("a file already completed before pause is left alone", async () => {
  pause = () => { throw Error("not active"); };
  await start();
  assert.deepEqual(calls, ["pause"]);
});

test("passing the download back to Chrome does not interrupt a manual resume", async () => {
  native = () => { item.paused = false; return ok(); };
  await start();
  assert.deepEqual(calls, ["pause", "download"]);
});

test("a Chrome cancellation failure recovers and warns about possible duplicates", async () => {
  cancel = () => { throw Error("cannot cancel"); };
  await start();
  assert.deepEqual(calls, ["pause", "download", "cancel", "resume", "notification"]);
});

test("disabled automation still allows explicit right-click handoff", async () => {
  setting.automatic = false;
  await start();
  const info = { menuItemId: "flowget-link", linkUrl: item.url };
  await chrome.contextMenus.onClicked.fire(info, { incognito: true });
  await chrome.contextMenus.onClicked.fire(info, {});
  assert.deepEqual(calls, ["download"]);
  assert.equal(messages[0][1].automatic, false);
  assert.equal(messages[0][1].filename, "");
  assert.equal(messages[0][1].size, -1);
});

test("a failed right-click handoff notifies without creating or pausing browser downloads", async () => {
  native = async () => ({ ok: false });
  await chrome.contextMenus.onClicked.fire({ menuItemId: "flowget-link", linkUrl: item.url });
  assert.deepEqual(calls, ["download", "notification"]);
});

test("private, dangerous, unsupported and already handled items are ignored", async () => {
  const clean = { ...item };
  for (const patch of [
    { incognito: true }, { danger: "file" }, { danger: "asyncScanning" },
    { mime: "text/html; charset=UTF-8" }, { url: "file:///private" },
    { finalUrl: "blob:https://example.org/opaque" }, { url: "https://account:secret@example.org/" },
    { byExtensionId: "other" }, { filename: "page.mhtml" }, { filename: "test.LNK" },
    { state: "complete" }, { paused: true }, { finalUrl: "https://example.org/a%2ebat" }
  ]) {
    item = { ...clean, ...patch };
    await start();
    assert.deepEqual(calls, [], JSON.stringify(patch));
  }
});
