const HOST = "com.flowget.bridge";

async function send(message, timeout) {
  let timer;
  try {
    const reply = await Promise.race([
      chrome.runtime.sendNativeMessage(HOST, message),
      new Promise(resolve => { timer = setTimeout(() => resolve(null), timeout); })
    ]);
    if (reply?.ok === true) return { ok: true };
    const error = typeof reply?.error === "string" && reply.error.trim();
    return { ok: false, error: error ? error.slice(0, 160) : "桌面端未确认，请检查连接。" };
  } catch {
    return { ok: false, error: "无法连接轻舟下载，请检查桌面端设置。" };
  } finally {
    clearTimeout(timer);
  }
}

export const ping = async () => (await send({ type: "ping" }, 4000)).ok;

export function webLink(value) {
  try {
    const url = new URL(value);
    if (!["http:", "https:"].includes(url.protocol) || url.username || url.password) return "";
    url.hash = "";
    return url.href;
  } catch {
    return "";
  }
}

export function handoff(url, automatic, filename = "", size = -1) {
  return send({
    type: "download", url, automatic,
    filename: filename.split(/[\\/]/).pop(),
    size: Number.isSafeInteger(size) && size > 0 ? size : -1,
    expiresAt: Date.now() + 11500
  }, 15000).then(reply => reply.ok);
}

export function sendVideo({ url, format, filename }) {
  return send({
    type: "download", url, automatic: false, video: true, hls: format === "HLS",
    filename, size: -1, expiresAt: Date.now() + 11500
  }, 15000);
}
