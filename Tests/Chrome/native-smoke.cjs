// node Tests/Chrome/native-smoke.cjs <registered FlowGet.exe> [Chrome for Testing chrome.exe]
// The host must already be registered. This test never changes browser registration.
const assert = require("node:assert/strict");
const http = require("node:http");
const fs = require("node:fs");
const path = require("node:path");
const { spawn, spawnSync } = require("node:child_process");
const { randomUUID, createHash } = require("node:crypto");
const { setTimeout: sleep } = require("node:timers/promises");
const { once } = require("node:events");

const exe = fs.realpathSync(process.argv[2]);
const extension = fs.realpathSync(path.join(path.dirname(exe), "Chrome"));
const local = process.env.LOCALAPPDATA;
const chromium = fs.realpathSync(process.argv[3] || path.join(local, "ms-playwright", "chromium-1208", "chrome-win64", "chrome.exe"));
const id = randomUUID().replaceAll("-", "");
const env = { ...process.env, FLOWGET_TEST_ID: id };
const root = path.resolve(local, "FlowGet", "test-" + id);
const downloads = path.join(root, "Downloads");
const marker = path.join(root, "chrome-connected");
const profile = path.join(root, "BrowserProfile");
const browserDownloads = path.join(root, "BrowserDownloads");
const file = "flowget-" + id + ".zip";
const chunk = Buffer.alloc(65536, 0x41);
const body = Buffer.concat(Array.from({length: 48}, () => chunk));
const hash = data => createHash("sha256").update(data).digest("hex");
const seen = [];
const server = http.createServer((req, res) => {
  if (req.url === "/") {
    res.writeHead(200, {"Content-Type":"text/html"});
    return res.end('<a href="/' + file + '" download>Download</a><script>setTimeout(() => document.querySelector("a").click(),2000)</script>');
  }
  if (req.url !== "/" + file) { res.writeHead(404); return res.end(); }
  seen.push({ userAgent: req.headers["user-agent"], range: req.headers.range || "-" });
  res.writeHead(200, {
    "Content-Type":"application/zip", "Content-Disposition":'attachment; filename="' + file + '"',
    "Content-Length":body.length, "Cache-Control":"no-store"
  });
  if (req.method === "HEAD") return res.end();
  let offset = 0;
  const timer = setInterval(() => {
    res.write(body.subarray(offset, offset += chunk.length));
    if (offset >= body.length) res.end();
  }, 65);
  res.on("close", () => clearInterval(timer));
});

async function run() {
  assert.ok(!fs.existsSync(root));
  fs.mkdirSync(path.join(profile, "Default"), { recursive: true });
  fs.mkdirSync(browserDownloads);
  fs.writeFileSync(path.join(profile, "Default", "Preferences"), JSON.stringify({
    download: { default_directory: browserDownloads, prompt_for_download: false }
  }));
  server.listen(0, "127.0.0.1");
  await once(server, "listening");
  console.log("Isolated test directory", root);
  const browser = spawn(chromium, [
    "--headless=new", "--no-default-browser-check", "--no-first-run",
    "--disable-background-networking", "--user-data-dir=" + profile,
    "--disable-extensions-except=" + extension, "--load-extension=" + extension,
    "http://127.0.0.1:" + server.address().port + "/"
  ], { windowsHide: true, env, stdio: "ignore" });
  try {
    const target = path.join(downloads, file);
    for (let i = 0; i < 120 && browser.exitCode === null && !fs.existsSync(target); i++) await sleep(250);
    await sleep(500);
    console.log({ connected: fs.existsSync(marker), seen, nativeFiles: fs.existsSync(downloads) && fs.readdirSync(downloads),
      browserFiles: fs.readdirSync(browserDownloads), browserExit: browser.exitCode });
    assert.ok(fs.existsSync(target), "No file produced by FlowGet in isolated folder");
    assert.equal(hash(fs.readFileSync(target)), hash(body));
    assert.ok(fs.existsSync(marker), "No native messaging acknowledgement");
    assert.ok(seen.length >= 2, "Expected a Chrome request and a FlowGet request");
    assert.ok(!fs.existsSync(path.join(browserDownloads, file)), "Duplicate browser download");
    console.log("Native handoff verified. SHA256", hash(body));
  } finally {
    if (browser.exitCode === null) {
      const exited = once(browser, "exit");
      browser.kill();
      await exited;
    }
    spawnSync(exe, ["--test-exit"], { windowsHide: true, env, timeout: 5000 });
    await sleep(800);
    if (fs.realpathSync(root) === root && path.basename(root) === "test-" + id)
      fs.rmSync(root, { recursive: true, maxRetries: 8, retryDelay: 250 });
  }
}
run().catch(error => { console.error(error); process.exitCode = 1; }).finally(() => server.close());
