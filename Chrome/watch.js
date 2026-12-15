import { biliHost, classify, ranked, sites } from "./media.js";

// Granting the optional origins is the opt-in. activeTab alone never enables this.
let permitted = chrome.permissions.contains(sites);
let writes = Promise.resolve();
const key = "mediaByTab";
const show = (tabId, count) => Promise.allSettled([
  chrome.action.setBadgeText({ tabId, text: count ? String(count) : null }),
  chrome.action.setBadgeBackgroundColor({ tabId, color: "#087F70" })
]);

// Serialize writes so rapid responses cannot overwrite each other, including on tab close.
function update(tabId, candidate = null) {
  writes = writes.then(async () => {
    if (!await permitted) return;
    const { mediaByTab = {} } = await chrome.storage.session.get(key);
    const existing = mediaByTab[tabId];
    if (candidate) {
      if (existing?.items.some(v => v.url === candidate.url && v.size === candidate.size)) return;
      const items = ranked([candidate, ...(existing?.items || [])]);
      mediaByTab[tabId] = { at: Date.now(), items };
      if (Object.keys(mediaByTab).length > 24) {
        const oldest = Object.keys(mediaByTab).sort((a, b) => mediaByTab[a].at - mediaByTab[b].at)[0];
        delete mediaByTab[oldest];
        await show(Number(oldest), 0);
      }
    } else {
      if (!existing) return;
      delete mediaByTab[tabId];
    }
    await chrome.storage.session.set({ mediaByTab });
    await show(tabId, mediaByTab[tabId]?.items.length);
  }).catch(() => {});
  return writes;
}

async function syncPermission() {
  permitted = chrome.permissions.contains(sites);
  if (await permitted) return;
  await writes;
  const { mediaByTab = {} } = await chrome.storage.session.get(key);
  await chrome.storage.session.remove(key);
  await Promise.all(Object.keys(mediaByTab).map(id => show(Number(id), 0)));
}
chrome.permissions.onAdded.addListener(syncPermission);
chrome.permissions.onRemoved.addListener(syncPermission);
chrome.tabs.onRemoved.addListener(id => update(id));
chrome.tabs.onUpdated.addListener((id, change) => {
  if (change.status === "loading" || change.url) return update(id);
});

export function fromHeaders({ url, responseHeaders = [], statusCode }) {
  const header = name => responseHeaders.find(h => h.name.toLowerCase() === name)?.value || "";
  const mime = header("content-type");
  if (!mime || !/^(video\/(?:mp4|webm)|application\/(?:vnd\.apple\.mpegurl|x-mpegurl|octet-stream)|audio\/(?:x-)?mpegurl)(?:;|$)/i.test(mime)) return null;
  const length = statusCode === 206 ? header("content-range").split("/")[1] : header("content-length");
  const item = classify({ url, mime, size: Number(length) || 0, score: 2 });
  if (item?.format === "HLS") item.size = 0;
  return item;
}

chrome.webRequest.onHeadersReceived.addListener(details => {
  if (details.tabId < 0 || details.method !== "GET" || ![200, 206].includes(details.statusCode)) return;
  void permitted.then(allowed => {
    if (!allowed) return;
    if (details.initiator && URL.canParse(details.initiator) && biliHost(new URL(details.initiator).hostname)) return;
    const item = fromHeaders(details);
    if (item) return update(details.tabId, item);
  });
}, { urls: sites.origins, types: ["media", "xmlhttprequest"] }, ["responseHeaders"]);
