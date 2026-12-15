// Run with "node Tests/Chrome/smoke.cjs" and Playwright Chromium installed.
// Uses a disposable headless browser profile. Only the native bridge is mocked.
const assert = require("node:assert/strict");
const http = require("node:http");
const path = require("node:path");
const fs = require("node:fs");
const { setTimeout: sleep } = require("node:timers/promises");
const playwright = require(require.resolve("playwright", {
  paths: [__dirname, path.join(process.env.APPDATA || "", "npm")]
}));
const root = fs.realpathSync(__dirname);
const tmp = fs.mkdtempSync(path.join(root, "smoke-"));
const extension = path.join(tmp, "Chrome");
const chunk = Buffer.alloc(65536, 21);
const server = http.createServer((req, res) => {
  if (req.url === "/") return res.end('<a href="/pass">pass</a><a href="/fail">fail</a><a href="/tiny">tiny</a><a href="/off">off</a>');
  if (req.url === "/videos") {
    res.writeHead(200, { "Content-Type": "text/html; charset=utf-8" });
    return res.end(`<title>网页视频样例</title>
      <video preload="none" src="/sample.mp4"></video>
      <video preload="none" title="另一段视频"><source src="/source" type="video/webm"></video>
      <video preload="none" src="/ads/ignored.mp4"></video>
      <video preload="none" src="/sample.mp4#t=3"></video>
      <script>fetch('/vod.m3u8')</script>`);
  }
  if (req.url === "/vod.m3u8") {
    res.writeHead(200, { "Content-Type": "application/vnd.apple.mpegurl" });
    return res.end("#EXTM3U");
  }
  const chunks = req.url === "/tiny" ? 1 : 50;
  res.writeHead(200, {
    "Content-Type": "application/zip",
    "Content-Disposition": 'attachment; filename="' + req.url.slice(1) + '.zip"',
    "Content-Length": chunks * chunk.length
  });
  let written = 0;
  const timer = setInterval(() => {
    res.write(chunk);
    if (++written === chunks) res.end();
  }, 20);
  res.on("close", () => clearInterval(timer));
});

async function run() {
  fs.cpSync(path.resolve(root, "../../Chrome"), extension, { recursive: true });
  // Test-only activeTab substitute. The Bilibili URL is routed to local HTML below.
  const manifestPath = path.join(extension, "manifest.json");
  const manifest = JSON.parse(fs.readFileSync(manifestPath, "utf8"));
  manifest.host_permissions = ["http://127.0.0.1/*", "https://www.bilibili.com/*"];
  fs.writeFileSync(manifestPath, JSON.stringify(manifest));
  const bridge = path.join(extension, "bridge.js");
  fs.writeFileSync(bridge, `
    globalThis.received = [];
    chrome.runtime.sendNativeMessage = async (host, request) => {
      if (request.type === "ping") return {ok: true};
      received.push(request);
      await new Promise(resolve => setTimeout(resolve, 150));
      return {ok: !request.url.endsWith("/fail")};
    };
  ` + fs.readFileSync(bridge, "utf8"));
  await new Promise(resolve => server.listen(0, "127.0.0.1", resolve));
  const context = await playwright.chromium.launchPersistentContext("", {
    channel: "chromium", headless: true, downloadsPath: tmp, acceptDownloads: true,
    args: ["--disable-extensions-except=" + extension, "--load-extension=" + extension]
  });
  try {
    const worker = context.serviceWorkers()[0] || await context.waitForEvent("serviceworker", { timeout: 8000 });
    const origin = "chrome-extension://lbflpgcmdfbicidccodbanjedapdiaab/";
    assert.equal(worker.url(), origin + "worker.js");
    const popup = await context.newPage();
    await popup.goto(origin + "popup.html");
    await popup.getByText("已连接").waitFor({timeout: 3000});
    const toggle = popup.getByRole("switch", { name: "自动接管下载" });
    await popup.locator("#automatic:enabled").waitFor({timeout: 3000});
    assert.equal(await toggle.isChecked(), true);

    const page = await context.newPage();
    const base = "http://127.0.0.1:" + server.address().port;
    await page.goto(base + "/videos", { waitUntil: "networkidle" });
    await page.bringToFront();
    await popup.locator("#scan").click();
    await popup.locator("#count").getByText("3", { exact: true }).waitFor({timeout: 3500});
    assert.equal(await popup.locator("#watch").isChecked(), false);
    const bounds = await popup.locator("body").boundingBox();
    assert.ok(bounds.width <= 380 && bounds.height <= 600, "Default popup fits Chrome");
    if (process.argv.includes("--preview")) console.log("PREVIEW " + (await popup.locator("body").screenshot()).toString("base64"));
    const hls = popup.locator(".video").filter({ hasText: "HLS" });
    await hls.getByRole("button").click();
    await hls.getByText("已发送").waitFor({timeout: 3000});
    const videos = await worker.evaluate(() => received.filter(r => r.video));
    assert.equal(videos.length, 1);
    assert.equal(videos[0].url, base + "/vod.m3u8");
    assert.match(videos[0].filename, /vod · 网页视频样例\.mp4$/);
    assert.equal(videos[0].hls, true);
    assert.equal(videos[0].automatic, false);
    console.log("Video discovery and selected HLS handoff passed");
    await context.route("https://www.bilibili.com/**", route => route.fulfill({
      contentType: "text/html; charset=utf-8",
      body: '<title>本地测试_哔哩哔哩_bilibili</title><video preload="none" src="/unrelated.mp4"></video>'
    }));
    await page.goto("https://www.bilibili.com/video/BV1xA411Y7wb/?tracking=ignored");
    await popup.locator("#scan").click();
    const bili = popup.locator(".video").filter({hasText: "B站视频"});
    await bili.getByText("本地测试.mp4").waitFor({timeout: 3000});
    assert.equal(await popup.locator(".video").count(), 1);
    await page.evaluate(() => history.pushState({}, "", "?p=3&tracking=ignored"));
    await bili.getByText("P3 · 本地测试.mp4").waitFor({timeout: 3000});
    await bili.getByRole("button").click();
    await bili.getByText("已发送").waitFor({timeout: 3000});
    const selected = await worker.evaluate(() => received.filter(r => r.video));
    assert.equal(selected.length, 2);
    assert.equal(selected[1].url, "https://www.bilibili.com/video/BV1xA411Y7wb/?p=3");
    assert.equal(selected[1].filename, "P3 · 本地测试.mp4");
    assert.equal(selected[1].hls, false);
    await page.evaluate(() => history.pushState({}, "", "/bangumi/play/ep123"));
    await popup.locator("#official").waitFor({timeout: 3000});
    assert.equal(await popup.locator(".video").count(), 0);
    await page.evaluate(() => {
      document.querySelector("video").setAttribute("data-drm", "true");
      history.pushState({}, "", "/video/av123/");
    });
    await popup.locator("#empty").filter({hasText: "DRM"}).waitFor({timeout: 3000});
    assert.equal(await popup.locator(".video").count(), 0);
    console.log("Local Bili selection, SPA episode switching and protected playback notices passed");
    await page.goto(base);
    for (const code of ["pass", "fail", "tiny", "off"]) {
      if (code === "off") {
        await toggle.click();
        await popup.getByText(/点击下载时由 Chrome 处理/).waitFor({timeout: 3000});
      }
      await page.getByRole("link", { name: code, exact: true }).click({ noWaitAfter: true, timeout: 5000 });
      let result;
      for (let i = 0; i < 100; i++) {
        await sleep(50);
        result = await worker.evaluate(async url => {
          const [item] = await chrome.downloads.search({url});
          if (!item) return null;
          const sent = received.filter(r => r.url === url);
          return { state: item.state, paused: item.paused, danger: item.danger, sent: sent.length, filename: sent[0]?.filename };
        }, base + "/" + code);
        if (result && result.state !== "in_progress") break;
      }
      console.log(code, result);
      if (code === "tiny" && result?.state === "complete") {
        assert.equal(result.sent, 0, "A browser-completed file must not be sent twice");
        continue;
      }
      assert.equal(result?.state, ["pass", "tiny"].includes(code) ? "interrupted" : "complete");
      assert.equal(result.sent, code === "off" ? 0 : 1);
    }
  } finally {
    await context.close();
  }
}
run().catch(error => { console.error(error); process.exitCode = 1; }).finally(() => {
  server.close();
  if (path.dirname(fs.realpathSync(tmp)) === root && path.basename(tmp).startsWith("smoke-"))
    fs.rmSync(tmp, { recursive: true, maxRetries: 3 });
});
