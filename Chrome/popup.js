import { ping } from "./bridge.js";
import { classify, filenameFor, labelVideos, pagePolicy, pageVideos, ranked, sites } from "./media.js";

const $ = id => document.getElementById(id);
const toggle = $("automatic");
const check = $("check");

async function checkConnection() {
  check.disabled = true;
  $("state").textContent = "连接中";
  const connected = await ping();
  check.dataset.state = connected ? "on" : "off";
  $("state").textContent = connected ? "已连接" : "未连接";
  $("warning").hidden = connected;
  check.disabled = false;
}

function showMode(enabled) {
  toggle.checked = enabled;
  toggle.disabled = false;
  $("hint").textContent = enabled
    ? "未接管的文件由 Chrome 继续下载。也可右键选择「用轻舟下载此链接」。"
    : "点击下载时由 Chrome 处理。右键仍可选择「用轻舟下载此链接」。";
}

function showLast(last) {
  if (!last) return;
  $("result").textContent = last.text;
  $("time").textContent = new Date(last.at).toLocaleTimeString("zh-CN", { hour: "2-digit", minute: "2-digit" });
  $("event").hidden = false;
}

toggle.addEventListener("change", async () => {
  toggle.disabled = true;
  try {
    await chrome.storage.local.set({ automatic: toggle.checked });
    showMode(toggle.checked);
  } catch {
    showMode(!toggle.checked);
    $("hint").textContent = "设置未保存，请稍后再试。";
  }
});
check.addEventListener("click", checkConnection);
checkConnection();
chrome.storage.local.get({ automatic: true }).then(({ automatic }) => showMode(automatic));
chrome.storage.session.get("last").then(({ last }) => showLast(last));
chrome.storage.session.onChanged.addListener(changes => showLast(changes.last?.newValue));
chrome.action.setBadgeText({ text: "" });

const watch = $("watch");
const scanButton = $("scan");
const sent = new Set();
let scannedTab;
let generation = 0;
let rescan;

async function readPage(tabId) {
  const run = allFrames => chrome.scripting.executeScript({
    target: { tabId, allFrames }, world: "ISOLATED", func: pageVideos
  });
  const frames = await run(true).catch(() => run(false));
  if (!frames.some(frame => frame.frameId === 0 && frame.result)) throw Error("网页不可读");
  return { frames, policy: pagePolicy(frames) };
}

function feedback(text, error = false) {
  $("message").hidden = false;
  $("message").textContent = text;
  $("message").dataset.error = String(error);
}

function videoRow(item) {
  const row = document.createElement("div");
  row.className = "video";
  const text = document.createElement("div");
  text.className = "meta";
  const name = document.createElement("strong");
  name.textContent = filenameFor(item);
  name.title = name.textContent;
  const subtitle = document.createElement("span");
  const details = [item.inferred ? "视频直链" : item.format];
  if (item.height) details.push(item.height + "p");
  if (item.duration) details.push(Math.floor(item.duration / 60) + ":" + String(item.duration % 60).padStart(2, "0"));
  if (item.size) details.push((item.size / 1048576).toFixed(1) + " MB");
  if (item.format === "B站视频") details.push(item.part ? "第 " + item.part + " 集" : "当前投稿", "含音频");
  else details.push(item.host);
  subtitle.textContent = details.join(" · ");
  subtitle.title = subtitle.textContent;
  text.append(name, subtitle);
  const button = document.createElement("button");
  button.disabled = sent.has(item.url);
  button.textContent = button.disabled ? "已发送" : "下载";
  button.addEventListener("click", async () => {
    button.disabled = true;
    button.textContent = "发送中";
    try {
      // Recheck for a player that became protected or changed episodes since the scan.
      const selectedAt = generation;
      const { policy } = await readPage(scannedTab);
      if (selectedAt !== generation || policy.blocked ||
          (policy.video || item.format === "B站视频") && policy.video?.url !== item.url) {
        await scan();
        return;
      }
      const result = await chrome.runtime.sendMessage({
        type: "selected-video", url: item.url, format: item.format, title: item.title || item.name
      });
      if (result?.ok) {
        sent.add(item.url);
        button.textContent = "已发送";
        feedback("已发送，请在轻舟下载中查看进度。");
        return;
      }
      feedback(result?.error || "桌面端没有响应。", true);
    } catch {
      feedback("发送失败，请检查桌面端连接。", true);
    }
    button.textContent = "重试";
    button.disabled = false;
  });
  row.append(text, button);
  return row;
}

async function scan() {
  const current = ++generation;
  scanButton.disabled = true;
  $("message").hidden = true;
  $("videos").replaceChildren();
  $("count").textContent = "0";
  $("empty").hidden = false;
  $("empty").textContent = "正在查找视频…";
  $("official").hidden = true;
  $("note").textContent = "支持 B 站普通投稿、MP4、WebM 和 HLS 点播。仅下载你有权保存的内容。";
  const list = [];
  let hint = "请先播放视频，再点「重新扫描」。如果仍找不到，可以开启自动发现后刷新网页。";
  try {
    const [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
    if (!tab || tab.incognito) throw Error();
    if (current !== generation) return;
    scannedTab = tab.id;
    const { frames, policy } = await readPage(tab.id);
    if (current !== generation) return;
    if (policy.blocked) {
      hint = policy.blocked;
      $("official").hidden = !policy.official;
      $("note").textContent = "";
      await chrome.action.setBadgeText({ tabId: tab.id, text: "" });
    } else if (policy.video) {
      list.push(policy.video);
      $("note").textContent = "自动选择无需登录即可获取的画质，将画面与声音合并为 MP4。仅下载你有权保存的公开视频。";
    } else {
      if (await chrome.permissions.contains(sites)) {
        const { mediaByTab } = await chrome.storage.session.get("mediaByTab");
        list.push(...(mediaByTab?.[tab.id]?.items || []));
        hint = "请刷新网页并播放视频，再点「重新扫描」。直播、DRM 视频和独立分片无法下载。";
      }
      for (const { result } of frames) {
        if (result) list.push(...result.items.map(classify));
      }
      for (const item of list) if (item && !item.title) item.title = frames[0]?.result?.title;
    }
  } catch {
    list.length = 0;
    hint = "请在普通网页上播放视频，再点击工具栏的轻舟图标。浏览器内部页面无法扫描。";
  }
  if (current !== generation) return;
  const videos = labelVideos(ranked(list));
  $("count").textContent = String(videos.length);
  $("empty").hidden = videos.length > 0;
  $("empty").textContent = hint;
  $("videos").replaceChildren(...videos.map(videoRow));
  scanButton.disabled = false;
}

async function permissionStatus() {
  watch.checked = await chrome.permissions.contains(sites);
  watch.disabled = false;
}
watch.addEventListener("change", async () => {
  watch.disabled = true;
  const want = watch.checked;
  try {
    if (want) await chrome.permissions.request(sites);
    else await chrome.permissions.remove(sites);
  } catch { /* Explain the resulting permission state below. */ }
  await permissionStatus();
  await scan();
  if (watch.checked !== want) feedback(want ? "未授权，仍可手动扫描当前页。" : "请在 Chrome 扩展设置里取消网站权限。", true);
  else if (want) feedback("已开启，请刷新网页并播放视频。");
});
scanButton.addEventListener("click", scan);
chrome.tabs.onUpdated.addListener((id, change) => {
  if (id !== scannedTab || !(change.url || change.title)) return;
  clearTimeout(rescan);
  rescan = setTimeout(scan, 180);
});
permissionStatus();
scan();
