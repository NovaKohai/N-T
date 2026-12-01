if (typeof importScripts === 'function') { importScripts('bridge.js', 'sniff.js'); }
const { http, ack, transfer, mimeOf, extractCdFilename } = NDMBridge;
const { ingest, upsert, resetTracking, listItems, withInfo, isMediaResponse, fromDom, suggestedName, typeOfFile, typeOfItem, withDefaults, hostOf, isPaused, isBlacklisted } = NeoSniff;
const PAUSE_KEY = 'neodm.pause', SCHEMA = 2;
const MAX_METHODS = 1000;
const methods = new Map(), initialUrls = new Map(), redirectTargets = new Map(), headerHints = new Map();
let observations = new Map();
const bypassedUrls = new Map();
function isBypassed(url, finalUrl) {
  if (bypassedUrls.size === 0) return false;
  const now = Date.now();
  for (const [k, time] of bypassedUrls.entries()) {
    if (now - time > 60000) bypassedUrls.delete(k);
  }
  if (url && bypassedUrls.has(url)) { bypassedUrls.delete(url); return true; }
  if (finalUrl && bypassedUrls.has(finalUrl)) { bypassedUrls.delete(finalUrl); return true; }
  return false;
}
// The desktop app shows an options dialog and replies only after the user decides. The host sends {pending:true} every ~15 s while the app is
// alive and the dialog is open; each one restarts a short idle timer, so the wait is unbounded while the app answers and ends (browser download
// restarted) only when it goes silent. A host that does not send pending frames (older install) keeps the old 330 s limit.
const PING_TIMEOUT_MS = 12000, DOWNLOAD_TIMEOUT_MS = 330000, PENDING_IDLE_MS = 60000;

/* ---- preferences: capture on by default, media-type filter, session-scoped pause (chrome.storage.session resets with the browser) ---- */
let prefsCache = null;
const canWatchStorage = typeof chrome?.storage?.onChanged?.addListener === 'function';
if (canWatchStorage) {
  chrome.storage.onChanged.addListener((changes, area) => {
    if ((area === 'local' && (changes.captureEnabled || changes.cookiesEnabled || changes.mediaTypes || changes.blacklistDomains))
      || (area === 'session' && changes[PAUSE_KEY])) {
      prefsCache = null;
    }
  });
}

async function ensureDefaults() {
  const s = await chrome.storage.local.get(['schema', 'captureEnabled', 'mediaTypes']);
  if (s.schema >= SCHEMA) return;
  const set = { schema: SCHEMA };
  if (typeof s.captureEnabled !== 'boolean') set.captureEnabled = true; // never chosen explicitly -> on; an explicit choice is kept
  if (!s.mediaTypes) set.mediaTypes = withDefaults();
  await chrome.storage.local.set(set);
  prefsCache = null;
}

async function prefs() {
  if (canWatchStorage && prefsCache) return prefsCache;
  const s = await chrome.storage.local.get(['captureEnabled', 'cookiesEnabled', 'mediaTypes', 'blacklistDomains']);
  const pause = (await chrome.storage.session.get(PAUSE_KEY))[PAUSE_KEY];
  const p = {
    capture: s.captureEnabled !== false,
    cookies: s.cookiesEnabled !== false,
    types: withDefaults(s.mediaTypes),
    pause: { all: pause?.all === true, hosts: Array.isArray(pause?.hosts) ? pause.hosts : [] },
    blacklist: Array.isArray(s.blacklistDomains) ? s.blacklistDomains : []
  };
  if (canWatchStorage) prefsCache = p;
  return p;
}
ensureDefaults().catch(() => {});
async function status(text) { await chrome.storage.local.set({ status: text }); }
function native(request, timeoutMs = request?.action === 'ping' ? PING_TIMEOUT_MS : DOWNLOAD_TIMEOUT_MS) {
  return new Promise((resolve, reject) => {
    const port = chrome.runtime.connectNative('com.ndm.bridge');
    let done = false;
    const finish = (error, reply) => { if (done) return; done = true; clearTimeout(timer); port.disconnect(); error ? reject(error) : resolve(reply); };
    let timer = setTimeout(() => finish(new Error('Bridge timed out')), timeoutMs);
    port.onMessage.addListener(reply => {
      if (reply?.pending === true && !done) { clearTimeout(timer); timer = setTimeout(() => finish(new Error('Bridge stopped answering')), PENDING_IDLE_MS); return; }
      finish(null, reply);
    });
    port.onDisconnect.addListener(() => finish(new Error(chrome.runtime.lastError?.message || 'Bridge disconnected')));
    try { port.postMessage(request); } catch (e) { finish(e); }
  });
}
async function send(request, tab) {
  if (tab?.incognito) throw new Error('Incognito tabs are not captured by N&T');
  if (!http(request.url) || (request.method && request.method !== 'GET')) throw new Error('Only direct HTTP(S) GET URLs are supported');
  const p = await prefs();
  request.cookie = '';
  if (p.cookies && await chrome.permissions.contains({ permissions: ['cookies'] })) {
    // Never log cookies. Preserve browser cookie-store selection when available.
    const stores = await chrome.cookies.getAllCookieStores();
    const store = stores.find(s => s.tabIds.includes(tab?.id));
    const cookies = await chrome.cookies.getAll({ url: request.url, ...(store ? { storeId: store.id } : {}) });
    request.cookie = cookies.map(c => `${c.name}=${c.value}`).join('; ');
  }
  const reply = await native({ ...request, keepAlive: true }); // keepAlive: older hosts ignore it and answer once, as before
  if (reply?.ok === false && typeof reply.error === 'string') { const e = new Error(reply.error); e.cancelled = reply.cancelled === true; throw e; } // cancelled: the user pressed Cancel in the app dialog
  if (!ack(reply)) throw new Error('Application did not durably accept the download');
  return reply;
}

/* ---- per-tab media list: survives MV3 worker restarts through chrome.storage.session ---- */
const tabCache = new Map(), tabQueues = new Map(), lastBadge = new Map();
const key = tabId => 'neodm.media.' + tabId;
const pageKey = url => {
  try {
    const u = new URL(url);
    u.hash = '';
    if (/(^|\.)youtube\.com$/i.test(u.hostname) && u.pathname === '/watch') {
      const v = u.searchParams.get('v');
      return u.origin + u.pathname + (v ? '?v=' + v : '');
    }
    return u.href;
  } catch { return ''; }
};
async function loadTab(tabId) {
  if (tabCache.has(tabId)) return tabCache.get(tabId);
  const stored = (await chrome.storage.session.get(key(tabId)))[key(tabId)];
  const state = stored && Array.isArray(stored.items) ? stored : { page: '', items: [] };
  tabCache.set(tabId, state); return state;
}
/** Serialize all mutations per tab. fn(state) mutates state and returns true when the list changed. */
function mutateTab(tabId, fn) {
  const next = (tabQueues.get(tabId) || Promise.resolve()).then(async () => {
    const state = await loadTab(tabId), changed = fn(state);
    if (changed) {
      await chrome.storage.session.set({ [key(tabId)]: state });
      if (changed !== 'quiet') { await badge(tabId, state); await notifyTab(tabId, state); }
    } // 'quiet': trackers changed, the list did not
    return state;
  }).catch(() => undefined);
  tabQueues.set(tabId, next); return next;
}
async function badge(tabId, state) {
  const text = state.items.length ? String(state.items.length) : '';
  if (lastBadge.get(tabId) === text) return;
  const firstColor = !lastBadge.has(tabId);
  lastBadge.set(tabId, text);
  try {
    if (firstColor && text) await chrome.action.setBadgeBackgroundColor({ tabId, color: '#006c67' });
    await chrome.action.setBadgeText({ tabId, text });
  } catch {}
}
function visibleWithPrefs(state, p) {
  if (isPaused(p.pause, state.page, state.host) || isBlacklisted(p.blacklist, state.page, state.host)) return [];
  return listItems({ ...state, items: state.items.filter(i => p.types[typeOfItem(i)]) });
}
/** Items the ribbon may show: honours the type filter and the session pause for this page. */
async function visibleItems(state) {
  return visibleWithPrefs(state, await prefs());
}
/** Same list plus the informational row for segmented streams (popup only, never the ribbon). */
async function popupItems(state) {
  const p = await prefs();
  if (isPaused(p.pause, state.page, state.host) || isBlacklisted(p.blacklist, state.page, state.host)) return [];
  return withInfo(state, visibleWithPrefs(state, p));
}
const lastNotified = new Map();
async function notifyTab(tabId, state) {
  try {
    const items = await visibleItems(state);
    if (!items.length && !lastNotified.has(tabId)) return;
    const sig = JSON.stringify(items.map(i => [i.id, i.size, i.quality, i.complete, i.title]));
    if (lastNotified.get(tabId) === sig) return;
    lastNotified.set(tabId, sig);
    chrome.tabs.sendMessage(tabId, { type: 'neodm-media', items }, () => void chrome.runtime.lastError);
  } catch {}
}
async function refreshTabs() {
  try {
    for (const t of await chrome.tabs.query({})) {
      if (Number.isInteger(t.id) && http(t.url) && (tabCache.has(t.id) || lastNotified.has(t.id))) {
        notifyTab(t.id, await loadTab(t.id));
      }
    }
  } catch {}
}
function addItem(tabId, item) { return mutateTab(tabId, state => upsert(state, item)); }

function setCapped(map, k, v, max = 400) {
  if (!k) return;
  map.delete(k);
  map.set(k, v);
  if (map.size > max) map.delete(map.keys().next().value);
}
function headerVal(headers, name) {
  if (!Array.isArray(headers)) return '';
  const want = name.toLowerCase();
  for (const h of headers) if (h && typeof h.name === 'string' && h.name.toLowerCase() === want) return String(h.value || '');
  return '';
}
function recordHeaderHint(details) {
  if (!details || details.method && details.method !== 'GET') return;
  const cd = headerVal(details.responseHeaders, 'content-disposition');
  const ct = mimeOf(headerVal(details.responseHeaders, 'content-type'));
  const cdName = extractCdFilename(cd);
  const ctLower = ct.toLowerCase();
  const nonHtmlType = ctLower && !ctLower.startsWith('text/html') && ctLower !== 'application/xhtml+xml' && ctLower !== 'text/javascript' && ctLower !== 'application/javascript' && ctLower !== 'text/css';
  if (!cdName && !nonHtmlType) return;
  const finalUrl = http(details.url) ? details.url : '';
  const entry = { filename: cdName, mime: nonHtmlType ? ct : '', finalUrl, time: Date.now() };
  setCapped(headerHints, details.url, entry);
  const startUrl = initialUrls.get(details.requestId);
  if (startUrl && startUrl !== details.url) {
    const prev = headerHints.get(startUrl);
    if (!prev || cdName || !prev.filename) setCapped(headerHints, startUrl, entry);
  }
}
function lookupHeaderHint(finalUrl, origUrl) {
  const now = Date.now();
  for (const u of [finalUrl, origUrl]) {
    if (!u) continue;
    const h = headerHints.get(u);
    if (h && now - h.time < 60000) return h;
    headerHints.delete(u);
  }
  const r = redirectTargets.get(origUrl);
  if (r && now - r.time < 60000) {
    const h = headerHints.get(r.finalUrl);
    return { filename: h?.filename || '', mime: h?.mime || '', finalUrl: r.finalUrl };
  }
  return undefined;
}

chrome.webRequest.onBeforeRedirect?.addListener(details => {
  if (details.method && details.method !== 'GET') return;
  const target = details.redirectUrl;
  if (!http(target)) return;
  const startUrl = initialUrls.get(details.requestId) || details.url;
  setCapped(redirectTargets, details.url, { finalUrl: target, time: Date.now() });
  if (startUrl) setCapped(redirectTargets, startUrl, { finalUrl: target, time: Date.now() });
  const rcd = extractCdFilename(headerVal(details.responseHeaders, 'content-disposition'));
  if (rcd) setCapped(headerHints, startUrl || details.url, { filename: rcd, mime: '', finalUrl: target, time: Date.now() });
}, { urls: ['http://*/*', 'https://*/*'] }, ['responseHeaders']);

// Capture Content-Disposition and non-HTML MIME on top/sub frame download navigations before Chromium tears down or skips onCreated.
chrome.webRequest.onHeadersReceived.addListener(details => {
  recordHeaderHint(details);
}, { urls: ['http://*/*', 'https://*/*'], types: ['main_frame', 'sub_frame'] }, ['responseHeaders']);

chrome.webRequest.onHeadersReceived.addListener(async details => {
  recordHeaderHint(details);
  if (!isMediaResponse(details) || details.tabId < 0) return;
  if (typeof chrome.tabs?.get === 'function') {
    try {
      const tab = await chrome.tabs.get(details.tabId);
      if (tab?.incognito) return;
    } catch { return; }
  }
  const types = (await prefs()).types; // e.g. images/GIFs are only collected while their type is ticked
  let origin = ''; try { origin = new URL(details.initiator || details.documentUrl).origin; } catch {}
  await mutateTab(details.tabId, state => {
    const changed = ingest(state, details, types);
    if (origin && origin !== 'null' && state.host !== origin) { state.host = origin; return true; }
    return changed;
  });
}, { urls: ['http://*/*', 'https://*/*'], types: ['media', 'xmlhttprequest', 'other', 'object', 'image'] }, ['responseHeaders']);
chrome.tabs.onUpdated.addListener((tabId, change) => {
  if (!change.url) return;
  const page = pageKey(change.url); // also fires for SPA (pushState) navigation, e.g. the next YouTube video
  mutateTab(tabId, state => {
    if (state.page === page) return false;
    const first = !state.page; state.page = page;
    if (!first) resetTracking(state); // first sighting after a worker restart must not wipe items already sniffed
    return true;
  });
});
chrome.tabs.onRemoved.addListener(tabId => {
  tabCache.delete(tabId); tabQueues.delete(tabId); lastNotified.delete(tabId); lastBadge.delete(tabId);
  chrome.storage.session.remove(key(tabId));
});

chrome.runtime.onInstalled.addListener(async () => {
  await ensureDefaults();
  try { await chrome.action.setBadgeBackgroundColor({ color: '#006c67' }); } catch {}
  await chrome.contextMenus.removeAll();
  chrome.contextMenus.create({ id: 'link', title: 'Download link with N&T', contexts: ['link'] });
  chrome.contextMenus.create({ id: 'media', title: 'Download media with N&T', contexts: ['video', 'audio', 'image'] });
  chrome.contextMenus.create({ id: 'all-links', title: 'Download all links with N&T', contexts: ['page'] });
  chrome.contextMenus.create({ id: 'all-media', title: 'Download all media on this page with N&T', contexts: ['page'] });
});

const BATCH_CHUNK_SIZE = 150;
const BATCH_FRAME_BUDGET_BYTES = 54 * 1024;

function utf8Bytes(str) {
  let bytes = 0;
  for (let i = 0; i < str.length; i++) {
    const c = str.charCodeAt(i);
    if (c < 0x80) bytes += 1;
    else if (c < 0x800) bytes += 2;
    else if (c >= 0xd800 && c <= 0xdbff && i + 1 < str.length) { bytes += 4; i++; }
    else bytes += 3;
  }
  return bytes;
}

function byteLen(obj) {
  return utf8Bytes(JSON.stringify(obj));
}

function splitBatchPayloads(links, pageUrl, cookies) {
  const referer = pageUrl || '';
  let cookie = cookies || '';
  const overhead = byteLen({ action: 'batch-chunk', batchId: 'batch_00000000_00000', chunkIndex: 99, totalChunks: 99, isLastChunk: false, referer, cookie, urls: [] });
  if (overhead > BATCH_FRAME_BUDGET_BYTES) cookie = '';
  const groups = [];
  let current = [];
  let currentBytes = byteLen({ action: 'batch-chunk', batchId: 'batch_00000000_00000', chunkIndex: 99, totalChunks: 99, isLastChunk: false, referer, cookie, urls: [] });
  for (const url of links) {
    const entryBytes = utf8Bytes(JSON.stringify(url)) + 1;
    if (current.length > 0 && (current.length >= BATCH_CHUNK_SIZE || currentBytes + entryBytes > BATCH_FRAME_BUDGET_BYTES)) {
      groups.push(current);
      current = [];
      currentBytes = byteLen({ action: 'batch-chunk', batchId: 'batch_00000000_00000', chunkIndex: 99, totalChunks: 99, isLastChunk: false, referer, cookie, urls: [] });
    }
    current.push(url);
    currentBytes += entryBytes;
  }
  if (current.length > 0) groups.push(current);
  if (groups.length === 0) groups.push([]);
  return { groups, referer, cookie };
}

async function sendBatchChunks(links, pageUrl, cookies) {
  const batchId = 'batch_' + Date.now().toString(36) + '_' + Math.random().toString(36).slice(2, 7);
  const { groups, referer, cookie } = splitBatchPayloads(links, pageUrl, cookies);
  const totalChunks = groups.length;
  for (let i = 0; i < totalChunks; i++) {
    const isLastChunk = (i === totalChunks - 1);
    const request = {
      action: 'batch-chunk',
      batchId,
      chunkIndex: i,
      totalChunks,
      isLastChunk,
      referer,
      cookie,
      urls: groups[i]
    };
    const reply = await native(request, 15000);
    if (reply?.ok === false) throw new Error(reply.error || 'Batch chunk was rejected by N&T.');
  }
}

chrome.contextMenus.onClicked.addListener(async (info, tab) => {
  try {
    if (tab?.incognito) throw new Error('Incognito tabs are not captured by N&T.');
    if (info.menuItemId === 'all-links' || info.menuItemId === 'all-media') {
      if (!tab || !Number.isInteger(tab.id)) throw new Error('No active tab found.');
      const action = info.menuItemId === 'all-links' ? 'grab-links' : 'grab-media';
      const response = await new Promise(resolve => {
        chrome.tabs.sendMessage(tab.id, { action }, res => {
          if (chrome.runtime.lastError || !res) resolve(null);
          else resolve(res);
        });
      });
      if (!response || !Array.isArray(response.links) || response.links.length === 0) {
        await status(info.menuItemId === 'all-links' ? 'No downloadable links found on this page.' : 'No media links found on this page.');
        return;
      }
      const pageUrl = response.pageUrl || tab.url || info.pageUrl || '';
      const p = await prefs();
      let cookies = '';
      try {
        if (p.cookies && chrome.cookies && await chrome.permissions.contains({ permissions: ['cookies'] })) {
          const stores = await chrome.cookies.getAllCookieStores().catch(() => []);
          const store = stores.find(s => s.tabIds.includes(tab.id));
          const list = await chrome.cookies.getAll({ url: pageUrl, ...(store ? { storeId: store.id } : {}) }).catch(() => []);
          if (Array.isArray(list) && list.length > 0) {
            cookies = list.map(c => `${c.name}=${c.value}`).join('; ');
          }
        }
      } catch {}

      await sendBatchChunks(response.links, pageUrl, cookies);
      await status(`Sent ${response.links.length} link(s) to N&T.`);
      return;
    }
    const url = info.menuItemId === 'link' ? info.linkUrl : info.srcUrl;
    if (!http(url)) throw new Error('Not a direct HTTP(S) URL. Blob, data and protected streams are unsupported.');
    const refUrl = http(tab?.url) ? tab.url : (http(info.pageUrl) ? info.pageUrl : '');
    await send({ url, fileName: '', referer: refUrl, method: 'GET' }, tab);
    await status('Accepted by N&T');
  } catch (e) { await status(e.message); }
});
chrome.webRequest.onBeforeRequest.addListener(details => {
  // Keep the initial method across redirects. Unknown requests after worker restart are not captured.
  const method = methods.get(details.requestId) || details.method;
  methods.set(details.requestId, method);
  if (methods.size > MAX_METHODS) methods.delete(methods.keys().next().value);
  if (!initialUrls.has(details.requestId)) setCapped(initialUrls, details.requestId, details.url, MAX_METHODS);
  const now = Date.now(), previous = observations.get(details.url);
  // A POST on the same URL makes correlation ambiguous; retain its veto for 60s.
  observations.set(details.url, { method: previous?.method !== 'GET' && previous && now - previous.time < 60000 ? previous.method : method, time: now });
  if (observations.size > 500) observations.delete(observations.keys().next().value);
}, { urls: ['http://*/*', 'https://*/*'] });
const forget = details => { methods.delete(details.requestId); initialUrls.delete(details.requestId); };
chrome.webRequest.onCompleted.addListener(forget, { urls: ['http://*/*', 'https://*/*'] });
chrome.webRequest.onErrorOccurred.addListener(forget, { urls: ['http://*/*', 'https://*/*'] });
// The browser's own decision (Content-Disposition, redirects, sniffed type) arrives here; it is remembered for the capture below. suggest() is never called, so the browser is not delayed.
const suggested = new Map();
chrome.downloads.onDeterminingFilename?.addListener(item => {
  suggested.set(item.id, { filename: item.filename, mime: item.mime });
  if (suggested.size > 100) suggested.delete(suggested.keys().next().value);
});
chrome.downloads.onCreated.addListener(async item => {
  if (item.incognito || isBypassed(item.url, item.finalUrl)) return;
  const p = await prefs();
  if (!p.capture || isPaused(p.pause, item.referrer, item.finalUrl, item.url) || isBlacklisted(p.blacklist, item.referrer, item.finalUrl, item.url)) return;
  const rawHint = suggested.get(item.id); suggested.delete(item.id);
  const netHint = lookupHeaderHint(item.finalUrl, item.url);
  const hint = (rawHint || netHint) ? {
    filename: rawHint?.filename || netHint?.filename || '',
    mime: rawHint?.mime || netHint?.mime || '',
    finalUrl: netHint?.finalUrl || ''
  } : undefined;
  const probeUrl = (item.finalUrl && item.finalUrl !== item.url ? item.finalUrl : '') || hint?.finalUrl || item.finalUrl || item.url;
  if (!p.types[typeOfFile(item.filename || hint?.filename || probeUrl, item.mime || hint?.mime)]) return; // type not ticked: the browser keeps it
  const observed = observations.get(item.url), final = observations.get(item.finalUrl || item.url), redirected = hint?.finalUrl ? observations.get(hint.finalUrl) : undefined;
  const now = Date.now();
  const fresh = o => o?.method === 'GET' && now - o.time < 60000;
  const notPost = observed?.method !== 'POST' && final?.method !== 'POST' && redirected?.method !== 'POST';
  const isGet = notPost && (fresh(observed) || fresh(final) || fresh(redirected));
  const result = await transfer(item, chrome.downloads, req => send(req), isGet, hint);
  if (!result.skipped) await status(result.ok ? 'Taken over by N&T; the browser download was removed' : result.error);
});

async function downloadItem(tab, id, quality) {
  const baseId = String(id || '').split('#')[0];
  const state = await loadTab(tab.id), item = state.items.find(i => i.id === id || i.id === baseId);
  if (!item) return { ok: false, error: 'This media is no longer available on the page.' };
  let title = tab?.title || '';
  if (!title && Number.isInteger(tab?.id)) {
    try { const t = await chrome.tabs.get(tab.id); if (t?.title) title = t.title; } catch {}
  }
  let targetUrl = (item.isHls && item.rawUrl) ? item.rawUrl : item.url;
  if (quality) {
    const qStr = String(quality).trim();
    if (qStr) targetUrl = (targetUrl.split('#')[0]) + (qStr.startsWith('#') ? qStr : '#' + qStr);
  }
  const referer = (item.documentUrl && http(item.documentUrl)) ? item.documentUrl
    : (http(tab?.url) ? tab.url : (item.initiator && http(item.initiator) ? item.initiator : ''));
  const request = url => ({ url, fileName: suggestedName(item, title, quality), referer, method: 'GET' });
  try { return await send(request(targetUrl), tab); }
  catch (e) {
    // The URL without range parameters failed to start: try the URL exactly as the page requested it, once.
    if (!e?.cancelled && item.rawUrl && item.rawUrl !== targetUrl && http(item.rawUrl)) {
      try { return await send(request(item.rawUrl), tab); } catch (e2) { e = e2; }
    }
    return { ok: false, error: e?.message || 'N&T did not acknowledge this URL.' };
  }
}
chrome.runtime.onMessage.addListener((message, sender, respond) => {
  if (sender.id !== chrome.runtime.id || !message || sender.tab?.incognito) return false;
  const popup = sender.url?.split(/[?#]/)[0] === chrome.runtime.getURL('popup.html');
  const page = Number.isInteger(sender.tab?.id) && sender.frameId === 0 && http(sender.url); // content script in a top frame
  if (page && message.action === 'media-list') { loadTab(sender.tab.id).then(visibleItems).then(items => respond({ items })); return true; }
  if (page && message.action === 'media-dom') {
    const sources = Array.isArray(message.sources) ? message.sources.slice(0, 50) : [];
    const found = sources.map(s => fromDom(String(s?.url), s?.tag === 'audio' ? 'audio' : 'video', Number(s?.duration) || 0, Number(s?.height) || 0, Number(s?.width) || 0, String(s?.pageUrl || ''), String(s?.title || ''))).filter(Boolean);
    const mse = sources.some(s => /^blob:/i.test(String(s?.url))); // a blob: player streams through MediaSource: the network pieces are not files
    mutateTab(sender.tab.id, state => {
      let changed = false;
      if (mse && !state.mse) { state.mse = true; changed = true; }
      for (const item of found) {
        if (upsert(state, item)) changed = true;
      }
      return changed;
    }).then(() => respond({ ok: true })); return true;
  }
  if (page && message.action === 'media-download') { downloadItem(sender.tab, String(message.id), message.quality).then(respond); return true; }
  if (popup && message.action === 'popup-media' && Number.isInteger(message.tabId)) { loadTab(message.tabId).then(popupItems).then(items => respond({ items }), () => respond({ items: [] })); return true; }
  if (popup && message.action === 'popup-download' && Number.isInteger(message.tab?.id)) { downloadItem({ id: message.tab.id, url: String(message.tab.url || ''), title: String(message.tab.title || '') }, String(message.id), message.quality).then(respond); return true; }
  if (popup && message.action === 'pause-set') {
    setPause(message).then(respond, () => respond({ ok: false })); return true;
  }
  if (page && message.action === 'force-download' && typeof message.url === 'string') {
    (async () => {
      try {
        const tab = sender.tab;
        const referer = message.referer || (tab && http(tab.url) ? tab.url : '');
        const fileName = typeof message.fileName === 'string' ? message.fileName : '';
        await send({ url: message.url, fileName, referer, method: 'GET' }, tab);
        await status('Accepted by N&T');
        respond({ ok: true });
      } catch (e) {
        respond({ ok: false, error: e?.message || 'Download was not accepted' });
      }
    })();
    return true;
  }
  if ((popup || page) && message.action === 'bypass-download' && typeof message.url === 'string') {
    bypassedUrls.set(message.url, Date.now());
    if (bypassedUrls.size > 200) bypassedUrls.delete(bypassedUrls.keys().next().value);
    return false;
  }
  if ((popup || page) && message.action === 'blacklist-get') {
    chrome.storage.local.get(['blacklistDomains']).then(s => respond({ domains: Array.isArray(s.blacklistDomains) ? s.blacklistDomains : [] }));
    return true;
  }
  if ((popup || page) && message.action === 'blacklist-add') {
    const domain = blockedHost(message.domain);
    chrome.storage.local.get(['blacklistDomains']).then(async s => {
      const list = Array.isArray(s.blacklistDomains) ? s.blacklistDomains : [];
      if (!domain) { respond({ ok: false, error: 'Enter a site name such as example.com.', domains: list }); return; }
      if (list.length >= 500 && !list.includes(domain)) { respond({ ok: false, error: 'The blocked list is full. Remove a site first.', domains: list }); return; }
      if (!list.includes(domain)) {
        list.push(domain);
        await chrome.storage.local.set({ blacklistDomains: list });
        prefsCache = null;
        await refreshTabs();
      }
      respond({ ok: true, domain, domains: list });
    });
    return true;
  }
  if (popup && message.action === 'blacklist-remove') {
    const domain = String(message.domain || '').trim().toLowerCase();
    chrome.storage.local.get(['blacklistDomains']).then(async s => {
      let list = Array.isArray(s.blacklistDomains) ? s.blacklistDomains : [];
      list = list.filter(d => d !== domain);
      await chrome.storage.local.set({ blacklistDomains: list });
      prefsCache = null;
      await refreshTabs();
      respond({ ok: true, domains: list });
    });
    return true;
  }
  if (!popup || message.action !== 'test') return false;
  native({ action: 'ping' }).then(respond, () => respond({ ok: false, error: 'Native host unavailable. Check installation.' }));
  return true;
});

/** What the user typed or pasted (a host, or a whole address) -> the bare host name the blocked list matches on, or '' when it is not one.
 *  A pasted "https://www.example.com/page" used to be stored verbatim and then never matched anything. */
function blockedHost(input) {
  let text = String(input || '').trim().toLowerCase();
  if (!text || text.length > 2048) return '';
  if (text.includes('://')) { try { text = new URL(text).hostname; } catch { return ''; } }
  else text = text.split(/[/?#]/)[0].replace(/^[^@]*@/, '').replace(/:\d+$/, '');
  text = text.replace(/^\.+|\.+$/g, '').replace(/^www\./, '');
  if (text.length > 253 || !/^[a-z0-9-]+(\.[a-z0-9-]+)*$/.test(text)) return '';
  return text;
}

/** Session-scoped pause. scope 'all' = every site; scope 'site' = one hostname. on=false re-enables it. */
async function setPause({ scope, host, on }) {
  const p = (await prefs()).pause;
  const nextPause = { all: p.all, hosts: [...p.hosts] };
  if (scope === 'all') nextPause.all = on === true;
  else if (scope === 'site') {
    const h = String(host || '').toLowerCase();
    if (!h || !/^[a-z0-9.\-:\[\]]+$/.test(h)) return { ok: false, error: 'No site to pause.' };
    nextPause.hosts = nextPause.hosts.filter(x => x !== h);
    if (on === true) nextPause.hosts.push(h);
  } else return { ok: false };
  prefsCache = null;
  await chrome.storage.session.set({ [PAUSE_KEY]: nextPause });
  await refreshTabs();
  return { ok: true, pause: nextPause };
}
