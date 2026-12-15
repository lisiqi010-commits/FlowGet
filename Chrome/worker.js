import { handoff, ping, sendVideo, webLink } from "./bridge.js";
import { biliHost, biliVideo, classify, filenameFor } from "./media.js";
import "./watch.js";

const menuId = "flowget-link";
const pending = new Map();
const skipFile = /\.(m?html?|xhtml|xht|mht|url|lnk|scf|hta|bat|cmd|reg|vbs?|vbe|js|jse|wsf|wsh|scr|ps1|crx)[. ]*$/i;
const skipMime = /^(text\/html|application\/(xhtml\+xml|x-chrome-extension)|multipart\/related)(;|$)/i;

chrome.runtime.onInstalled.addListener(async () => {
  void ping();
  await chrome.contextMenus.removeAll();
  chrome.contextMenus.create({
    id: menuId, title: "用轻舟下载此链接", contexts: ["link"],
    targetUrlPatterns: ["http://*/*", "https://*/*"]
  });
});

// Store only status text for regular downloads.
async function report(text, ok, notify = false) {
  const work = [
    chrome.storage.session.set({ last: { text, at: Date.now() } }),
    chrome.action.setBadgeBackgroundColor({ color: ok ? "#087F70" : "#B55325" }),
    chrome.action.setBadgeText({ text: ok ? "✓" : "!" })
  ];
  if (notify) {
    work.push(chrome.notifications.create("flowget-info", {
      type: "basic", iconUrl: "icon128.png", title: "轻舟下载", message: text
    }));
  }
  await Promise.allSettled(work);
}

// Keep the request alive if opening the desktop window closes the popup.
chrome.runtime.onMessage.addListener((message, sender, respond) => {
  if (sender.url !== chrome.runtime.getURL("popup.html") || message?.type !== "selected-video") return;
  const { url, format, title } = message;
  const mime = { MP4: "video/mp4", WebM: "video/webm", HLS: "application/vnd.apple.mpegurl" }[format];
  const item = format === "B站视频" ? biliVideo(url, title) :
    typeof mime === "string" && classify({ url, mime, title });
  if (!item) {
    respond({ ok: false, error: "无法识别该视频链接。" });
    return;
  }
  sendVideo({ ...item, filename: filenameFor(item) }).then(reply => {
    respond(reply);
    return report(reply.ok ? "视频已发送到轻舟下载" : "视频发送失败，请重试", reply.ok, !reply.ok);
  });
  return true;
});

chrome.contextMenus.onClicked.addListener(async (info, tab) => {
  if (info.menuItemId !== menuId || tab?.incognito) return;
  const url = webLink(info.linkUrl);
  if (!url) return report("请选择不含账号密码的 HTTP 或 HTTPS 链接。", false, true);
  if (biliHost(new URL(url).hostname)) {
    const item = biliVideo(url);
    if (!item) return report("请选择 B 站普通投稿的 BV 或 av 页面链接。", false, true);
    const reply = await sendVideo({ ...item, filename: filenameFor(item) });
    return report(reply.ok ? "已发送给轻舟下载" : reply.error, reply.ok, !reply.ok);
  }
  if (await handoff(url, false)) return report("已发送给轻舟下载", true);
  return report("发送失败，请检查桌面端连接和下载链接。", false, true);
});

function eligible(item) {
  if (!item || item.incognito || item.byExtensionId || item.state !== "in_progress" || item.error ||
      !["safe", "deepScannedSafe"].includes(item.danger) || skipMime.test(item.mime) ||
      skipFile.test(item.filename) || !webLink(item.url)) return false;
  const url = webLink(item.finalUrl || item.url);
  if (!url) return false;
  try {
    return !skipFile.test(decodeURIComponent(new URL(url).pathname));
  } catch {
    return false;
  }
}

async function lookup(id) {
  const [item] = await chrome.downloads.search({ id });
  return item;
}

async function takeOver(id, entry) {
  let pausedHere = false;
  let accepted = false;
  try {
    const { automatic } = await chrome.storage.local.get({ automatic: true });
    if (!automatic) return;
    const current = await lookup(id);
    if (!eligible(current) || current.paused) return;

    await chrome.downloads.pause(id);
    pausedHere = true;
    // Chrome can finish writing a fully buffered response even after pause succeeds.
    // If the filename gate was skipped, let that completion settle before sending.
    if (!entry.naming) await new Promise(resolve => setTimeout(resolve, 75));
    const item = await lookup(id);
    if (!item?.paused || !eligible(item) || skipFile.test(entry.name)) return;
    if (!entry.naming && item.totalBytes > 0 && item.bytesReceived >= item.totalBytes) return;
    const url = webLink(item.finalUrl || item.url);
    accepted = await handoff(url, true, item.filename || entry.name, item.totalBytes);
    if (!accepted) return;

    // A user may have resumed, cancelled or otherwise changed the task during the handshake.
    const latest = await lookup(id);
    if (latest?.paused && eligible(latest) && webLink(latest.finalUrl || latest.url) === url) {
      await chrome.downloads.cancel(id);
      pausedHere = false;
      await report("已交给轻舟下载", true);
    }
  } catch {
    // A fast, completed download can disappear before pause. Never cancel it blindly.
  } finally {
    if (pausedHere) {
      try {
        const latest = await lookup(id).catch(() => null);
        if (!latest || (latest.paused && latest.state === "in_progress")) {
          await chrome.downloads.resume(id);
          if (accepted) await report("轻舟已接收，请检查 Chrome 是否重复下载。", false, true);
          else await report("未接管，已由 Chrome 继续下载", false);
        }
      } catch {
        await report("请按 Ctrl+J 检查 Chrome 中的下载状态。", false, true);
      }
    }
  }
}

chrome.downloads.onCreated.addListener(item => {
  if (item.paused || !eligible(item) || pending.has(item.id)) return;
  const entry = { name: item.filename || "" };
  pending.set(item.id, entry);
  entry.done = takeOver(item.id, entry).finally(() => pending.delete(item.id));
  return entry.done;
});

// While deciding, hold Chrome's filename step to prevent a second Save As prompt.
// The browser always gets its own original filename suggestion back on fallback.
chrome.downloads.onDeterminingFilename.addListener((item, suggest) => {
  const entry = pending.get(item.id);
  if (!entry) return suggest();
  entry.naming = true;
  entry.name = item.filename || entry.name;
  entry.done.then(() => suggest(), () => suggest());
  return true;
});
