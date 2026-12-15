import { webLink } from "./bridge.js";

export const sites = { origins: ["http://*/*", "https://*/*"] };
export const maxVideos = 16;

export function biliHost(host) {
  return /(?:^|\.)bilibili\.com\.?$/i.test(host);
}

// Only pass the public page ID and selected part. Never send player or CDN URLs.
export function biliVideo(value, title = "") {
  let page;
  try { page = new URL(value); } catch { return null; }
  if (page.protocol !== "https:" || page.port || page.username || page.password ||
      !/^(?:www\.|m\.)?bilibili\.com$/.test(page.hostname)) return null;
  const raw = page.pathname.match(/^\/video\/(BV[A-Za-z0-9]{10}|av[1-9]\d{0,18})\/?$/i)?.[1];
  if (!raw) return null;
  const id = (/^av/i.test(raw) ? "av" : "BV") + raw.slice(2);
  const part = page.searchParams.get("p");
  if (part !== null && (!/^[1-9]\d{0,4}$/.test(part) || Number(part) > 10000 || page.searchParams.getAll("p").length > 1)) return null;
  const url = "https://www.bilibili.com/video/" + id + "/" + (part ? "?p=" + part : "");
  const clean = title.trim().replace(/(?:\s*[_\-–—|]\s*(?:哔哩哔哩|bilibili))+\s*$/i, "").trim();
  return { format: "B站视频", url, title: clean || id, part, host: "www.bilibili.com" };
}

// Any protected player takes priority over every frame and cached network result.
export function pagePolicy(frames) {
  const main = frames.find(frame => frame.frameId === 0)?.result;
  const bili = Boolean(main?.biliUrl);
  if (frames.some(frame => frame.result?.protectedPlayback)) {
    return { blocked: "检测到 DRM 或加密播放，轻舟不支持下载。请使用平台提供的播放或离线缓存功能。", official: bili };
  }
  if (bili) {
    const video = biliVideo(main.biliUrl, main.title);
    return video ? { video } : {
      blocked: "轻舟只支持 B 站普通公开视频。番剧、课程等内容请在官方客户端播放或按授权缓存。", official: true
    };
  }
  return {};
}

// Runs in the page's isolated world, only following a toolbar click.
export function pageVideos() {
  const items = [];
  const title = document.title.slice(0, 140);
  const biliUrl = /(?:^|\.)bilibili\.com\.?$/i.test(location.hostname) ? location.href : "";
  const players = Array.from(document.querySelectorAll("video, audio"));
  const protectedPlayback = players.some(player =>
    player.mediaKeys || player.webkitKeys || player.msKeys ||
    ["data-drm", "data-encrypted"].some(name => {
      const value = player.getAttribute(name);
      return value !== null && !/^(false|0|no|none|clear)$/i.test(value);
    }));
  if (protectedPlayback || biliUrl) return { title, biliUrl, protectedPlayback, items };
  for (const video of players.filter(p => p.localName === "video").slice(0, 32)) {
    if (video.srcObject || video.duration === Infinity) continue;
    const info = {
      title: (video.title || video.getAttribute("aria-label") || title).slice(0, 140),
      height: video.videoHeight, duration: Math.floor(video.duration || 0), score: video.paused ? 4 : 5
    };
    const loaded = Boolean(video.videoWidth || video.videoHeight || video.duration > 0);
    for (const url of [video.currentSrc, video.src]) {
      if (/^https?:/i.test(url) && url.length < 8192) {
        items.push({ ...info, url, loaded: loaded && url === (video.currentSrc || video.src) });
      }
    }
    for (const source of Array.from(video.querySelectorAll("source")).slice(0, 16)) {
      if (!source.hasAttribute("src") || source.src.length >= 8192) continue;
      const active = source.src === video.currentSrc;
      items.push({ url: source.src, mime: source.type.slice(0, 100), title: info.title, score: 3,
        loaded: loaded && active, height: active ? info.height : 0 });
    }
  }
  const resources = performance.getEntriesByType("resource").slice(-600).reverse();
  for (const { name, initiatorType } of resources) {
    if (items.length >= 100) break;
    if (["video", "fetch", "xmlhttprequest", "other"].includes(initiatorType) &&
        name.length < 8192 && /\.(mp4|webm|m3u8)(?:[?#]|$)/i.test(name)) {
      items.push({ url: name, title, score: 1 });
    }
  }
  return { title, items };
}

const mimeFormats = {
  "video/mp4": "MP4", "video/webm": "WebM", "application/vnd.apple.mpegurl": "HLS",
  "application/x-mpegurl": "HLS", "audio/mpegurl": "HLS", "audio/x-mpegurl": "HLS"
};

export function classify(raw) {
  const url = webLink(raw.url);
  if (!url || url.length >= 8192) return null;
  const parsed = new URL(url);
  if (biliHost(parsed.hostname) || /(?:^|\.)bilivideo\.(?:com|cn)$/i.test(parsed.hostname)) return null;
  let path;
  try { path = decodeURIComponent(parsed.pathname); } catch { return null; }
  if (/\.(?:m4s|mpd|ts|aac|m4a|vtt|key|cmfv|cmfa|exe|msi|bat|lnk|html?|js|cmd|ps1|txt)$/i.test(path) ||
      /(?:^|[\/_.-])(?:ads?|adroll|preroll|doubleclick|vast|tracking|drm|encrypted|dash|init|live|fragment|seg(?:ment)?|chunk)(?:[\/_.-]|\d|$)/i.test(parsed.hostname + path) ||
      /[?&](?:range|bytestart|byteend|segment|frag|sq)=/i.test(parsed.search)) return null;
  const mime = (raw.mime || "").split(";")[0].trim().toLowerCase();
  const suffix = path.match(/\.(mp4|webm|m3u8)$/i)?.[1].toLowerCase();
  const loadedStream = raw.loaded && !mime && !/\.[a-z0-9]{1,8}$/i.test(path) && !/\/(?:watch|embed)\/?$/i.test(path);
  const format = Object.hasOwn(mimeFormats, mime) ? mimeFormats[mime] :
    ["", "application/octet-stream", "binary/octet-stream"].includes(mime) &&
    (({ mp4: "MP4", webm: "WebM", m3u8: "HLS" })[suffix] || (loadedStream && "MP4"));
  if (!format) return null;
  const height = raw.height || Number(path.match(/(?:^|\D)(2160|1440|1080|720|480|360)p\b/i)?.[1]) || 0;
  const name = path.split("/").pop().replace(/\.(mp4|webm|m3u8)$/i, "");
  return { url, format, name, host: parsed.hostname, title: raw.title, score: raw.score || 0,
    height, size: raw.size || 0, duration: raw.duration || 0, inferred: Boolean(loadedStream) };
}

export function ranked(items) {
  const unique = new Map();
  for (const item of items.filter(Boolean).sort((a, b) =>
    b.score - a.score || b.height - a.height || b.size - a.size)) {
    const earlier = unique.get(item.url);
    if (!earlier) unique.set(item.url, item);
    else {
      if (earlier.inferred && !item.inferred) {
        earlier.format = item.format;
        earlier.inferred = false;
      }
      earlier.size ||= item.size;
      earlier.title ||= item.title;
      earlier.height ||= item.height;
    }
  }
  return [...unique.values()].slice(0, maxVideos);
}

export function labelVideos(items) {
  const labels = items.map(item => item.title || item.name || "网页视频");
  return items.map((item, i) => {
    const title = labels[i];
    const same = labels.filter(label => label === title).length;
    if (same === 1) return item;
    const leaf = item.name && item.name !== title && item.name.length <= 32 && !/^[a-z0-9]{18,}$/i.test(item.name)
      ? item.name : item.format;
    const detail = item.height ? item.height + "p" : leaf;
    return { ...item, title: (i + 1) + " · " + detail + " · " + title };
  });
}

export function filenameFor(item) {
  const suffix = item.format === "WebM" ? ".webm" : ".mp4";
  let title = (item.title || item.name || "网页视频")
    .replace(/[\p{Cc}\p{Cf}<>:"/\\|?*]/gu, " ").replace(/\s+/g, " ")
    .trim().replace(/\.(?:mp4|webm|m3u8)$/i, "").replace(/^[. ]+|[. ]+$/g, "");
  if (!title || /^(?:con|prn|aux|nul|com\d|lpt\d)(?:\.|$)/i.test(title)) title = "网页视频";
  const part = item.format === "B站视频" && item.part ? "P" + item.part + " · " : "";
  return part + Array.from(title).slice(0, 70).join("") + suffix;
}
