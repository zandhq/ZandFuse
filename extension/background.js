// Hands browser downloads to the ZandFuse app through native messaging.
// If the app cannot take one, the browser simply carries on with it.
const HOST = "com.zandfuse.host";

const enabled = async () => (await chrome.storage.local.get({ on: true })).on;

async function showState() {
  const on = await enabled();
  chrome.action.setBadgeText({ text: on ? "" : "off" });
  chrome.action.setTitle({ title: on ? "ZandFuse catches downloads. Click to switch off." : "ZandFuse is off. Click to switch on." });
}

function ask(message) {
  return new Promise((resolve) => {
    chrome.runtime.sendNativeMessage(HOST, message, (reply) => resolve(!chrome.runtime.lastError && reply?.ok === true));
  });
}

async function handOver(url, fileName, referrer) {
  const headers = { "User-Agent": navigator.userAgent };
  if (referrer && /^https?:/.test(referrer)) headers.Referer = referrer;
  const cookies = await chrome.cookies.getAll({ url });
  if (cookies.length) headers.Cookie = cookies.map((c) => `${c.name}=${c.value}`).join("; ");
  return ask({ url, fileName, headers });
}

chrome.downloads.onCreated.addListener(async (item) => {
  const url = item.finalUrl || item.url;
  if (item.state !== "in_progress" || !/^https?:/.test(url) || item.byExtensionId === chrome.runtime.id || !(await enabled())) return;
  try { await chrome.downloads.pause(item.id); } catch { /* already finished or not pausable */ }
  const [now] = await chrome.downloads.search({ id: item.id });
  if (!now || now.state === "complete") return;
  const name = (now.filename || "").split(/[\\/]/).pop() || undefined;
  if (await handOver(url, name, item.referrer)) {
    await chrome.downloads.cancel(item.id);
    await chrome.downloads.erase({ id: item.id });
  } else {
    try { await chrome.downloads.resume(item.id); } catch { /* it was never paused */ }
  }
});

chrome.runtime.onInstalled.addListener(() => {
  chrome.contextMenus.create({ id: "link", title: "Download with ZandFuse", contexts: ["link", "image", "video", "audio"] });
  showState();
});
chrome.runtime.onStartup.addListener(showState);

chrome.contextMenus.onClicked.addListener(async (info) => {
  const url = info.linkUrl || info.srcUrl;
  if (url && /^https?:/.test(url) && !(await handOver(url, undefined, info.pageUrl))) chrome.downloads.download({ url });
});

chrome.action.onClicked.addListener(async () => {
  await chrome.storage.local.set({ on: !(await enabled()) });
  showState();
});
