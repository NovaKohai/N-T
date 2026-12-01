'use strict';
/* Media sniffing, per-tab state, and ribbon DOM tests. jsdom is the only dependency (npm ci --prefix tests). */
const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs'), path = require('node:path');
const { JSDOM } = require('jsdom');
const S = require('../extension/sniff.js');
const { makeBackground, response, tick, json, source } = require('./extension-harness.cjs');
const MB = 1024 * 1024;
const gv = (q, extra = {}) => response('https://rr1---sn-abc.googlevideo.com/videoplayback?' + new URLSearchParams({ expire: '1', id: 'o-abc', ...q }), q.mime || 'video/mp4', 2000, extra);

test('sniff: direct media by Content-Type with size >= 512 KB; boundary and below', () => {
  const ok = S.classify(response('https://cdn.example/movie.mp4', 'video/mp4', 5 * MB));
  assert.deepEqual(json(ok), { id: 'https://cdn.example/movie.mp4', url: 'https://cdn.example/movie.mp4', rawUrl: 'https://cdn.example/movie.mp4', groupKey: 'https://cdn.example/movie.mp4', kind: 'video', track: 'file', complete: true, size: 5 * MB, quality: '', mime: 'video/mp4', source: 'net' });
  assert.equal(S.classify(response('https://cdn.example/a.mp4', 'video/mp4', 512 * 1024)).size, 512 * 1024);
  assert.equal(S.classify(response('https://cdn.example/a.mp4', 'video/mp4', 512 * 1024 - 1)), null);
  assert.equal(S.classify(response('https://cdn.example/a.mp3', 'audio/mpeg; charset=x', 3 * MB)).kind, 'audio');
  assert.equal(S.classify(response('https://cdn.example/a.mp4', 'video/mp4', null)), null, 'unknown size is not offered');
});
test('sniff: 206 responses use the Content-Range total, not the chunk length', () => {
  const d = response('https://cdn.example/a.webm', 'video/webm', 100, { statusCode: 206 }); d.responseHeaders.push({ name: 'content-range', value: 'bytes 0-99/7340032' });
  assert.equal(S.classify(d).size, 7340032);
  const star = response('https://cdn.example/a.webm', 'video/webm', 900000, { statusCode: 206 }); star.responseHeaders.push({ name: 'Content-Range', value: 'bytes 0-899999/*' });
  assert.equal(S.classify(star), null);
});
test('sniff: HLS streams are captured as complete MP4 stream items', () => {
  for (const [url, type] of [
    ['https://c.example/x.m3u8', 'application/vnd.apple.mpegurl'],
    ['https://c.example/x', 'application/x-mpegURL'],
    ['https://c.example/x', 'audio/mpegurl'],
    ['https://c.example/stream.php?file=master.m3u8', 'application/octet-stream'],
    ['https://c.example/live?source=manifest.m3u8&token=xyz', 'text/plain'],
  ]) {
    const item = S.classify(response(url, type, 9 * MB));
    assert.ok(item, url + ' ' + type);
    assert.equal(item.isHls, true);
    assert.equal(item.track, 'stream');
    assert.equal(item.complete, true);
  }
});
test('sniff: DASH manifests (.mpd) are classified as stream items', () => {
  for (const [url, type] of [
    ['https://c.example/x.mpd', 'application/dash+xml'],
    ['https://c.example/x', 'video/vnd.mpeg.dash.mpd'],
    ['https://c.example/manifest.mpd?token=123', 'application/dash+xml'],
  ]) {
    const item = S.classify(response(url, type, 9 * MB));
    assert.ok(item, url + ' ' + type);
    assert.equal(item.kind, 'video');
    assert.equal(item.track, 'stream');
    assert.equal(item.isHls, true);
    assert.equal(item.isDash, true);
  }
});
test('sniff: segments, non-media, POST, errors and non-tab requests are excluded', () => {
  for (const [url, type] of [
    ['https://c.example/seg1', 'video/MP2T'],
    ['https://c.example/s.ts', 'video/mp4'],
    ['https://c.example/s.ts?token=123', 'video/mp4'],
    ['https://c.example/segment?file=part.ts', 'video/mp4'],
    ['https://c.example/s.m4s', 'video/mp4'],
    ['https://c.example/seg', 'video/iso.segment'],
    ['https://c.example/p', 'text/html'],
    ['https://c.example/p', 'application/octet-stream'],
  ])
    assert.equal(S.classify(response(url, type, 9 * MB)), null, url + ' ' + type);
  assert.equal(S.classify(response('https://c.example/a.mp4', 'video/mp4', 9 * MB, { method: 'POST' })), null);
  assert.equal(S.classify(response('https://c.example/a.mp4', 'video/mp4', 9 * MB, { statusCode: 404 })), null);
  assert.equal(S.classify(response('https://c.example/a.mp4', 'video/mp4', 9 * MB, { tabId: -1 })), null);
  assert.equal(S.classify(response('ftp://c.example/a.mp4', 'video/mp4', 9 * MB)), null);
  assert.equal(S.classify(response('https://u:p@c.example/a.mp4', 'video/mp4', 9 * MB)), null);
});
test('sniff googlevideo: muxed itag 18/22 are complete videos with quality; range/rn/rbuf stripped; clen is the size', () => {
  const a = S.classify(gv({ itag: '18', mime: 'video/mp4', clen: '12345678', range: '0-1048575', rn: '1', rbuf: '9000' }));
  assert.equal(a.complete, true); assert.equal(a.track, 'muxed'); assert.equal(a.quality, '360p'); assert.equal(a.size, 12345678); assert.equal(a.kind, 'video');
  const u = new URL(a.url); for (const p of ['range', 'rn', 'rbuf']) assert.equal(u.searchParams.has(p), false); assert.equal(u.searchParams.get('itag'), '18'); assert.equal(u.searchParams.get('id'), 'o-abc');
  const b = S.classify(gv({ itag: '18', mime: 'video/mp4', clen: '12345678', range: '1048576-2097151', rn: '2', rbuf: '1' }));
  assert.equal(b.id, a.id, 'every chunk of one stream maps to one item');
  const c = S.classify(gv({ itag: '22', mime: 'video/mp4', clen: '55000000' })); assert.equal(c.quality, '720p'); assert.equal(c.complete, true);
});
test('sniff googlevideo: audio-only and video-only streams are labelled and never complete', () => {
  const audio = S.classify(gv({ itag: '140', mime: 'audio/mp4', clen: '3000000' })); assert.equal(audio.track, 'audio-only'); assert.equal(audio.complete, false); assert.equal(audio.kind, 'audio');
  assert.equal(S.classify(gv({ itag: '251', mime: 'audio/webm', clen: '3000000' })).track, 'audio-only');
  const v = S.classify(gv({ itag: '137', mime: 'video/mp4', clen: '90000000' })); assert.equal(v.track, 'video-only'); assert.equal(v.complete, false); assert.equal(v.quality, '1080p');
  assert.equal(S.classify(gv({ itag: '248', mime: 'video/webm', clen: '90000000' })).complete, false);
  const unknown = S.classify(gv({ itag: '99999', mime: 'video/mp4', clen: '90000000' })); assert.equal(unknown.track, 'video-only'); assert.equal(unknown.complete, false, 'unknown itag must not be presented as complete');
  assert.equal(S.classify(gv({ itag: '18', clen: '90000000' })), null, 'no mime parameter -> not classified');
  assert.equal(S.classify(gv({ itag: '18', mime: 'video/mp4', clen: '400000' })), null, 'below size gate');
  assert.equal(S.classify(gv({ itag: '18', mime: 'video/mp4' })), null, 'no clen and tiny chunk');
  const cr = gv({ itag: '22', mime: 'video/mp4' }, { statusCode: 206 }); cr.responseHeaders.push({ name: 'Content-Range', value: 'bytes 0-1999/6000000' }); assert.equal(S.classify(cr).size, 6000000, 'falls back to Content-Range');
});
test('sniff: DOM items, merge precedence, newest first, cap', () => {
  assert.equal(S.fromDom('blob:https://x/1', 'video'), null); assert.ok(S.fromDom('https://x/a.m3u8', 'video')?.isHls); assert.ok(S.fromDom('https://x/a.mpd?x=1'.replace('?x=1', ''), 'video')?.isDash);
  assert.equal(S.fromDom('https://r1.googlevideo.com/videoplayback?itag=18', 'video'), null);
  const dom = S.fromDom('https://x/a.mp4', 'video'), net = S.classify(response('https://x/a.mp4', 'video/mp4', 4 * MB));
  let list = S.merge([], dom); list = S.merge(list, net); assert.equal(list.length, 1); assert.equal(list[0].size, 4 * MB); assert.equal(list[0].source, 'net'); assert.equal(list[0].mime, 'video/mp4');
  list = S.merge(list, dom); assert.equal(list[0].size, 4 * MB, 'DOM re-report does not erase sniffed size');
  let many = []; for (let i = 0; i < 40; i++) many = S.merge(many, S.fromDom(`https://x/${i}.mp4`, 'video')); assert.equal(many.length, 30); assert.equal(many[0].url, 'https://x/39.mp4');
});
test('file names: sanitized title + extension, track suffix, host-safe characters only', () => {
  const g = S.classify(gv({ itag: '18', mime: 'video/mp4', clen: '9000000' }));
  assert.equal(S.suggestedName(g, 'My: Clip? <1> - YouTube'), 'My Clip 1 360p.mp4');
  const a = S.classify(gv({ itag: '140', mime: 'audio/mp4', clen: '9000000' })); assert.equal(S.suggestedName(a, 'Song'), 'Song (audio only).m4a');
  const v = S.classify(gv({ itag: '137', mime: 'video/mp4', clen: '9000000' })); assert.equal(S.suggestedName(v, 'Song'), 'Song 1080p (video only).mp4');
  assert.equal(S.suggestedName(g, ''), ''); assert.equal(S.suggestedName(g, '  . '), '');
  const bad = S.suggestedName(g, 'a/b\\c:d*e?f"g<h>i|j\u0001k'); assert.doesNotMatch(bad, /[\\/:*?"<>|\u0000-\u001f]/);
  assert.ok(S.suggestedName(g, 'x'.repeat(600)).length <= 255); assert.equal(S.safeName('CON'), 'CON_'); assert.equal(S.safeName('trailing dot...'), 'trailing dot');
  const direct = S.classify(response('https://cdn.example/files/movie.mkv', 'video/x-matroska', 9 * MB)); assert.equal(S.suggestedName(direct, 'Page'), 'Page.mkv');
  assert.equal(S.suggestedName(S.fromDom('https://cdn.example/files/movie.mp4', 'video'), 'Page'), '', 'real URL file names are left to the app for DOM sources');
});

/* ---- service worker integration ---- */
const clip = response('https://files.example/clip.mp4', 'video/mp4', 6 * MB);
test('worker: sniffed items persist in session storage, set badge, notify the tab, and survive a worker restart', async () => {
  const b = makeBackground(); b.hooks.headers(clip); b.hooks.headers(clip); await tick();
  assert.deepEqual(json(b.hooks['headers:args']), [{ urls: ['http://*/*', 'https://*/*'], types: ['media', 'xmlhttprequest', 'other', 'object', 'image'] }, ['responseHeaders']]);
  const stored = json(b.sessionData['neodm.media.7']); assert.equal(stored.items.length, 1); assert.equal(stored.items[0].size, 6 * MB);
  assert.equal(b.sentToTabs.length, 1, 'identical repeat does not re-notify'); assert.equal(b.sentToTabs[0].msg.type, 'neodm-media'); assert.equal(b.badge.at(-1).text, '1');
  const restarted = makeBackground({ sessionData: b.sessionData });
  const r = await restarted.message({ action: 'media-list' }, restarted.pageSender()); assert.equal(r.items.length, 1); assert.equal(r.items[0].url, 'https://files.example/clip.mp4');
});
test('worker: navigation clears the tab list (also SPA url change), hash-only change and first sighting do not; tab close removes', async () => {
  const b = makeBackground(); b.hooks.headers(clip); await tick();
  b.hooks.tabUpdated(7, { url: 'https://video.example/watch?v=1' }); await tick();
  assert.equal(json(b.sessionData['neodm.media.7']).items.length, 1, 'first url sighting after a restart keeps sniffed items');
  b.hooks.tabUpdated(7, { url: 'https://video.example/watch?v=1#t=30' }); await tick(); assert.equal(json(b.sessionData['neodm.media.7']).items.length, 1);
  b.hooks.tabUpdated(7, { title: 'x' }); await tick(); assert.equal(json(b.sessionData['neodm.media.7']).items.length, 1);
  b.hooks.tabUpdated(7, { url: 'https://video.example/watch?v=2' }); await tick();
  assert.equal(json(b.sessionData['neodm.media.7']).items.length, 0); assert.deepEqual(b.sentToTabs.at(-1).msg.items, []); assert.equal(b.badge.at(-1).text, '');
  b.hooks.headers(clip); await tick(); assert.equal(json(b.sessionData['neodm.media.7']).items.length, 1);
  b.hooks.tabRemoved(7); await tick(); assert.equal(b.sessionData['neodm.media.7'], undefined);
});
test('worker: items are per tab', async () => {
  const b = makeBackground(); b.hooks.headers(clip); b.hooks.headers({ ...clip, tabId: 8, url: 'https://files.example/other.mp4' }); await tick();
  assert.equal((await b.message({ action: 'media-list' }, b.pageSender({ id: 7, url: 'https://a.example/' }))).items.length, 1);
  assert.equal((await b.message({ action: 'media-list' }, b.pageSender({ id: 8, url: 'https://a.example/' }))).items[0].url, 'https://files.example/other.mp4');
});
test('worker: ribbon download sends chosen URL, tab referer and title-based fileName through the unchanged wire contract', async () => {
  const b = makeBackground();
  b.hooks.headers(gv({ itag: '18', mime: 'video/mp4', clen: '9000000', range: '0-99', rn: '1' }, { tabId: 7 })); b.hooks.headers(gv({ itag: '140', mime: 'audio/mp4', clen: '3000000' }, { tabId: 7 })); await tick();
  const list = (await b.message({ action: 'media-list' }, b.pageSender())).items; assert.equal(list.length, 2);
  const mux = list.find(i => i.track === 'muxed'), aud = list.find(i => i.track === 'audio-only');
  const r = await b.message({ action: 'media-download', id: mux.id }, b.pageSender()); assert.equal(r.ok, true); assert.equal(r.id, 'saved-1');
  const req = b.nativeRequests.at(-1); assert.deepEqual(Object.keys(req).sort(), ['cookie', 'fileName', 'keepAlive', 'method', 'referer', 'url']);
  assert.equal(req.url, mux.url); assert.equal(req.referer, 'https://video.example/watch?v=1'); assert.equal(req.fileName, 'My Clip 360p.mp4'); assert.equal(req.method, 'GET'); assert.equal(req.cookie, '');
  await b.message({ action: 'media-download', id: aud.id }, b.pageSender()); assert.equal(b.nativeRequests.at(-1).fileName, 'My Clip (audio only).m4a');
  const before = b.nativeRequests.length; const miss = await b.message({ action: 'media-download', id: 'https://evil.example/x.mp4' }, b.pageSender());
  assert.equal(miss.ok, false); assert.equal(b.nativeRequests.length, before, 'the page cannot make the worker download an URL it did not sniff');
});
test('worker: content script DOM sources are validated and merged; blob/credential URLs dropped, HLS captured', async () => {
  const b = makeBackground();
  await b.message({ action: 'media-dom', sources: [{ url: 'https://x.example/a.mp4', tag: 'video' }, { url: 'blob:https://x.example/1', tag: 'video' }, { url: 'https://x.example/l.m3u8', tag: 'video' }, { url: 'https://u:p@x.example/b.mp4', tag: 'audio' }, { url: 'https://x.example/c.mp3', tag: 'audio' }] }, b.pageSender());
  await tick(); const items = json(b.sessionData['neodm.media.7']).items; assert.deepEqual(items.map(i => [i.url, i.kind]).sort(), [['https://x.example/a.mp4', 'video'], ['https://x.example/c.mp3', 'audio'], ['https://x.example/l.m3u8', 'video']]);
});

/* ---- ribbon DOM (content.js) ---- */
function ribbon(items = [], { enabled = true, reply = { ok: true, id: 'job-1' } } = {}) {
  const dom = new JSDOM('<!doctype html><body><video src="https://files.example/a.mp4"></video></body>', { url: 'https://page.example/watch', runScripts: 'outside-only', pretendToBeVisual: true }), w = dom.window;
  const roots = [], origAttach = w.Element.prototype.attachShadow;
  w.Element.prototype.attachShadow = function (init) { const r = origAttach.call(this, init); roots.push({ host: this, root: r, mode: init.mode }); return r; };
  const sent = [], listeners = []; let storageChange;
  w.chrome = {
    runtime: { sendMessage: async m => { sent.push(m); if (m.action === 'media-list') return { items }; if (m.action === 'media-download') return reply instanceof Error ? Promise.reject(reply) : reply; return { ok: true }; }, onMessage: { addListener: f => listeners.push(f) } },
    storage: { local: { get: async () => (enabled ? {} : { ribbonEnabled: false }) }, onChanged: { addListener: f => { storageChange = f; } } },
  };
  w.eval(source('sniff.js')); w.eval(source('content.js'));
  const ui = () => roots.at(-1), text = () => ui().root.textContent;
  return { w, dom, sent, roots, ui, text, push: next => listeners.forEach(f => f({ type: 'neodm-media', items: next })), storageChange: v => storageChange({ ribbonEnabled: { newValue: v } }, 'local') };
}
const item = (o = {}) => ({ id: 'https://v.example/a.mp4', url: 'https://v.example/a.mp4', kind: 'video', track: 'muxed', complete: true, size: 12 * MB, quality: '720p', mime: 'video/mp4', source: 'net', ...o });
test('ribbon: closed shadow root, type/quality/size, button label; page cannot reach it; nothing without items', async () => {
  const none = ribbon([]); await tick(); assert.equal(none.roots.length, 0); assert.equal(none.w.document.querySelector('[data-neodm-ribbon]'), null);
  const r = ribbon([item()]); await tick(); assert.equal(r.roots.length, 1); assert.equal(r.ui().mode, 'closed');
  const host = r.w.document.querySelector('[data-neodm-ribbon]'); assert.ok(host); assert.equal(host.shadowRoot, null, 'closed root is invisible to page scripts');
  assert.match(r.text(), /Video · 720p · 12\.0 MB/); const btn = r.ui().root.querySelector('button.dl'); assert.equal(btn.textContent, 'Download with N&T');
  assert.ok(r.ui().root.querySelector('button.x'));
});
test('ribbon: rows are limited to standard resolutions (480p up to 8K); other qualities and audio-only rows are hidden, complete first', async () => {
  const r = ribbon([item({ id: 'a', track: 'audio-only', kind: 'audio', complete: false, quality: '', size: 3 * MB }), item({ id: 'v', track: 'video-only', complete: false, quality: '1080p', size: 80 * MB }), item({ id: 'l', track: 'video-only', complete: false, quality: '480p', size: 40 * MB }), item({ id: 'm' })]); await tick();
  const rows = [...r.ui().root.querySelectorAll('.row')]; assert.deepEqual(rows.map(x => x.dataset.id), ['m', 'v', 'l']);
  assert.match(rows[0].textContent, /Video · 720p · 12\.0 MB/); assert.doesNotMatch(rows[0].textContent, /not a complete|no sound|only/i);
  assert.match(rows[1].textContent, /Video only \(no sound\) · 1080p · 80\.0 MB/); assert.match(rows[1].textContent, /not a complete video/);
  assert.match(rows[2].textContent, /Video only \(no sound\) · 480p · 40\.0 MB/);
  assert.ok(!r.text().includes('Audio only'), 'audio-only rows are hidden while target qualities exist');
});
test('ribbon: pages without standard resolutions keep the full list with the partial labelling and ordering', async () => {
  const r = ribbon([item({ id: 'a', track: 'audio-only', kind: 'audio', complete: false, quality: '', size: 3 * MB }), item({ id: 'v', track: 'video-only', complete: false, quality: '360p', size: 80 * MB }), item({ id: 'm', quality: '' })]); await tick();
  const rows = [...r.ui().root.querySelectorAll('.row')]; assert.deepEqual(rows.map(x => x.dataset.id), ['m', 'a', 'v']);
  assert.match(rows[1].textContent, /Audio only · 3\.0 MB/); assert.match(rows[1].textContent, /not a complete video/); assert.match(rows[2].textContent, /Video only \(no sound\) · 360p · 80\.0 MB/);
});
test('ribbon: download sends only the item id, shows waiting then accepted; failure shows the error and allows retry', async () => {
  const r = ribbon([item()]); await tick();
  const click = () => r.ui().root.querySelector('button.dl').click();
  click(); assert.equal(r.ui().root.querySelector('button.dl').textContent, 'Waiting for N&T…'); assert.equal(r.ui().root.querySelector('button.dl').disabled, true); click();
  await tick(); assert.deepEqual(json(r.sent.filter(m => m.action === 'media-download')), [{ action: 'media-download', id: 'https://v.example/a.mp4' }]);
  assert.equal(r.ui().root.querySelector('button.dl').textContent, 'Sent'); assert.match(r.text(), /Accepted by N&T/);
  const f = ribbon([item()], { reply: { ok: false, error: 'Download cancelled by user' } }); await tick(); f.ui().root.querySelector('button.dl').click(); await tick();
  assert.match(f.text(), /Download cancelled by user/); assert.equal(f.ui().root.querySelector('button.dl').disabled, false); assert.equal(f.ui().root.querySelector('button.dl').textContent, 'Download with N&T');
  const e = ribbon([item()], { reply: new Error('worker gone') }); await tick(); e.ui().root.querySelector('button.dl').click(); await tick(); assert.match(e.text(), /unavailable/);
});
test('ribbon: updates from the worker, dismiss until something new appears, navigation clear removes it, setting toggles it', async () => {
  const r = ribbon([item()]); await tick();
  r.ui().root.querySelector('button.x').click(); assert.equal(r.w.document.querySelector('[data-neodm-ribbon]'), null);
  r.push([item()]); assert.equal(r.w.document.querySelector('[data-neodm-ribbon]'), null, 'same list stays dismissed');
  r.push([item({ id: 'https://v.example/b.mp4', url: 'https://v.example/b.mp4' }), item()]); assert.ok(r.w.document.querySelector('[data-neodm-ribbon]'), 'new item re-shows the ribbon'); assert.equal(r.ui().root.querySelectorAll('.row').length, 2);
  r.push([]); assert.equal(r.w.document.querySelector('[data-neodm-ribbon]'), null);
  r.push([item()]); r.storageChange(false); assert.equal(r.w.document.querySelector('[data-neodm-ribbon]'), null); r.storageChange(true); assert.ok(r.w.document.querySelector('[data-neodm-ribbon]'));
  const off = ribbon([item()], { enabled: false }); await tick(); assert.equal(off.w.document.querySelector('[data-neodm-ribbon]'), null);
});
test('ribbon: untrusted text (titles/URLs/errors) is rendered as text, never HTML; direct <video> sources are reported once; blob/encrypted skipped', async () => {
  const r = ribbon([item({ url: 'https://v.example/<img src=x onerror=1>.mp4', id: 'x' })], { reply: { ok: false, error: '<b>bad</b>' } }); await tick();
  r.ui().root.querySelector('button.dl').click(); await tick(); assert.equal(r.ui().root.querySelectorAll('img,b').length, 0);
  const dom = r.sent.filter(m => m.action === 'media-dom'); assert.equal(dom.length, 1); assert.deepEqual(json(dom[0].sources), [{ url: 'https://files.example/a.mp4', tag: 'video' }]);
  const d = r.w.document, blob = d.createElement('video'); blob.src = 'blob:https://page.example/z'; const drm = d.createElement('video'); drm.src = 'https://files.example/drm.mp4'; Object.defineProperty(drm, 'mediaKeys', { value: {} }); d.body.append(blob, drm);
  r.w.__neodmRibbon.refresh(); await tick(); assert.equal(r.sent.filter(m => m.action === 'media-dom').length, 1, 'unchanged source set is not re-sent');
});
test('ribbon: content script injected twice does not duplicate', async () => {
  const r = ribbon([item()]); await tick(); r.w.eval(source('content.js')); await tick(); assert.equal(r.w.document.querySelectorAll('[data-neodm-ribbon]').length, 1);
});
test('sniff: quality extraction from URL patterns and parameters', () => {
  assert.equal(S.extractQuality('https://cdn.example/8228336-1080p-av1.mp4'), '1080p');
  assert.equal(S.extractQuality('https://cdn.example/video_720p.m3u8'), '720p');
  assert.equal(S.extractQuality('https://cdn.example/video_4k.mp4'), '2160p');
  assert.equal(S.extractQuality('https://cdn.example/stream.mp4?res=1080'), '1080p');
  assert.equal(S.extractQuality('https://cdn.example/stream.mp4?resolution=720p'), '720p');
  assert.equal(S.extractQuality('https://cdn.example/hls/1080/index.m3u8'), '1080p');
  assert.equal(S.extractQuality('https://cdn.example/movie_1920x1080.mp4'), '1080p');
  assert.equal(S.extractQuality('https://cdn.example/plain-clip.mp4'), '');
});
test('ribbon: displays real video title and resolves quality from DOM video element', async () => {
  const dom = new JSDOM('<!doctype html><html><head><meta property="og:title" content="Awesome Clip Title - EPORNER"></head><body><video src="https://v.example/clip.mp4" width="1920" height="1080"></video></body></html>', { url: 'https://page.example/video/1', runScripts: 'outside-only', pretendToBeVisual: true }), w = dom.window;
  const v = w.document.querySelector('video');
  Object.defineProperty(v, 'videoHeight', { value: 1080 });
  Object.defineProperty(v, 'videoWidth', { value: 1920 });
  const roots = [], origAttach = w.Element.prototype.attachShadow;
  w.Element.prototype.attachShadow = function (init) { const r = origAttach.call(this, init); roots.push({ host: this, root: r, mode: init.mode }); return r; };
  const listeners = [];
  w.chrome = {
    runtime: { sendMessage: async m => { if (m.action === 'media-list') return { items: [{ id: 'https://v.example/clip.mp4', url: 'https://v.example/clip.mp4', kind: 'video', track: 'file', complete: true, size: 20 * MB, quality: '', mime: 'video/mp4', source: 'net' }] }; return { ok: true }; }, onMessage: { addListener: f => listeners.push(f) } },
    storage: { local: { get: async () => ({}) }, onChanged: { addListener: () => {} } },
  };
  w.eval(source('sniff.js')); w.eval(source('content.js'));
  await tick();
  const text = roots.at(-1).root.textContent;
  assert.match(text, /Awesome Clip Title/);
  assert.match(text, /1080p/);
  assert.match(text, /20\.0 MB/);
});

test('sniff: subtitle stream and manifest detection (.vtt, .srt)', () => {
  const vttResp = response('https://cdn.example/subtitles/en.vtt', 'text/vtt', 12345);
  const vttItem = S.inspect(vttResp).item;
  assert.ok(vttItem, 'vtt item detected');
  assert.equal(vttItem.kind, 'subtitle');
  assert.equal(vttItem.track, 'subtitle');
  assert.equal(vttItem.isSubtitle, true);
  assert.equal(S.extensionFor(vttItem), '.vtt');
  assert.equal(S.typeOfFile('subtitles.vtt'), 'document');

  const srtResp = response('https://cdn.example/subtitles/movie.srt', 'application/x-subrip', 54321);
  const srtItem = S.inspect(srtResp).item;
  assert.ok(srtItem, 'srt item detected');
  assert.equal(srtItem.kind, 'subtitle');
  assert.equal(S.extensionFor(srtItem), '.srt');
  assert.equal(S.typeOfFile('movie.srt'), 'document');

  const domSub = S.fromDom('https://cdn.example/sub.vtt', 'track', 0, 0, 0, 'https://page.example', 'English Subtitles');
  assert.ok(domSub, 'dom subtitle detected');
  assert.equal(domSub.kind, 'subtitle');
  assert.equal(domSub.title, 'English Subtitles');
});

test('blacklist: persistent domains bypass interception and media detection', () => {
  const blacklist = ['adserver.com', 'internal.corp'];
  assert.equal(S.isBlacklisted(blacklist, 'https://adserver.com/download.zip'), true);
  assert.equal(S.isBlacklisted(blacklist, 'https://sub.adserver.com/video.mp4'), true);
  assert.equal(S.isBlacklisted(blacklist, 'https://internal.corp/file.exe'), true);
  assert.equal(S.isBlacklisted(blacklist, 'https://goodsite.org/file.zip'), false);
  assert.equal(S.isBlacklisted([], 'https://adserver.com/download.zip'), false);
  assert.equal(S.isBlacklisted(null, 'https://adserver.com/download.zip'), false);
});

test('sniff: signed URLs and HLS manifests preserve time and signature parameters', () => {
  const signedHls = 'https://xzeroprice.com/m3u8/19544.m3u8?sig=abc&sig2=def&time=1730000000';
  const inspected = S.inspect(response(signedHls, 'application/vnd.apple.mpegurl', 1000));
  assert.ok(inspected.item, 'HLS item inspected');
  assert.equal(inspected.item.isHls, true);
  assert.equal(inspected.item.url, signedHls, 'HLS item.url preserves exact query parameters');
  assert.equal(inspected.item.rawUrl, signedHls);
  assert.equal(S.canonicalUrl(signedHls), signedHls, 'canonicalUrl preserves time on signed URLs');

  const iframeDetails = { ...response(signedHls, 'application/vnd.apple.mpegurl', 1000), initiator: 'https://xzeroprice.com', documentUrl: 'https://xzeroprice.com/embed/19544' };
  const iframeInspected = S.inspect(iframeDetails);
  assert.equal(iframeInspected.item.initiator, 'https://xzeroprice.com');
  assert.equal(iframeInspected.item.documentUrl, 'https://xzeroprice.com/embed/19544');

  const signedVideo = 'https://cdn.example/video.mp4?sig=123&time=9999&range=0-100';
  assert.equal(S.canonicalUrl(signedVideo), 'https://cdn.example/video.mp4?sig=123&time=9999', 'range stripped but signature and time kept');

  const unsignedVideo = 'https://cdn.example/video.mp4?_=12345&cb=abc&range=0-100';
  assert.equal(S.canonicalUrl(unsignedVideo), 'https://cdn.example/video.mp4', 'cachebusters stripped when no signature is present');
});

test('sniff: qualityBadgeInfo resolves badges for 4K, 1080p, 720p, audio and subtitles', () => {
  assert.deepEqual(S.qualityBadgeInfo({ quality: '2160p' }), { label: '4K UHD', cls: 'q-4k' });
  assert.deepEqual(S.qualityBadgeInfo({ quality: '4k' }), { label: '4K UHD', cls: 'q-4k' });
  assert.deepEqual(S.qualityBadgeInfo({ quality: '1440p' }), { label: '1440p', cls: 'q-2k' });
  assert.deepEqual(S.qualityBadgeInfo({ quality: '1080p' }), { label: '1080p HD', cls: 'q-1080p' });
  assert.deepEqual(S.qualityBadgeInfo({ quality: '720p' }), { label: '720p HD', cls: 'q-720p' });
  assert.deepEqual(S.qualityBadgeInfo({ quality: '480p' }), { label: '480p SD', cls: 'q-sd' });
  assert.deepEqual(S.qualityBadgeInfo({ kind: 'audio', track: 'audio-only' }), { label: 'AUDIO', cls: 'q-audio' });
  assert.deepEqual(S.qualityBadgeInfo({ kind: 'subtitle', isSubtitle: true }), { label: 'CC', cls: 'q-sub' });
  assert.deepEqual(S.qualityBadgeInfo({ isHls: true }), { label: 'HLS', cls: 'q-stream' });
  assert.deepEqual(S.qualityBadgeInfo({ isDash: true }), { label: 'DASH', cls: 'q-stream' });
});

test('ribbon: youtube item provides quality selector dropdown and dispatches selected quality', async () => {
  const ytItem = item({ id: 'https://www.youtube.com/watch?v=demo', url: 'https://www.youtube.com/watch?v=demo', title: 'Demo Video' });
  const r = ribbon([ytItem]); await tick();
  const select = r.ui().root.querySelector('select.quality-select');
  assert.ok(select, 'YouTube item renders quality dropdown');
  assert.ok(select.options.length >= 4, 'Has at least 4 quality presets');
  assert.equal(select.options[0].textContent, '1080p FHD (Best)');
  assert.equal(select.options[1].value, 'quality=720p');

  // Change to 720p and download
  select.value = 'quality=720p';
  select.dispatchEvent(new r.w.Event('change'));
  r.ui().root.querySelector('button.dl').click();
  await tick();
  const downloads = r.sent.filter(m => m.action === 'media-download');
  assert.equal(downloads.length, 1);
  assert.equal(downloads[0].id, 'https://www.youtube.com/watch?v=demo');
  assert.equal(downloads[0].quality, 'quality=720p');
});

test('ribbon: hover on video sets full opacity without flickering', async () => {
  const r = ribbon([item()]); await tick();
  const bar = r.ui().root.querySelector('.bar');
  assert.ok(bar, 'Ribbon bar is rendered');

  // Trigger pointerenter on bar
  bar.dispatchEvent(new r.w.Event('pointerenter'));
  assert.equal(bar.style.opacity, '1', 'Bar becomes fully opaque on hover');
});

test('ribbon: multi-video reconciliation, sticky video binding, and minimize state persistence', async () => {
  const dom = new JSDOM('<!doctype html><html><body><video id="v1" src="https://v.example/1.mp4"></video><video id="v2" src="https://v.example/2.mp4"></video></body></html>', { url: 'https://page.example/watch', runScripts: 'outside-only', pretendToBeVisual: true }), w = dom.window;
  const roots = [], origAttach = w.Element.prototype.attachShadow;
  w.Element.prototype.attachShadow = function (init) { const r = origAttach.call(this, init); roots.push({ host: this, root: r, mode: init.mode }); return r; };
  const listeners = [];
  const item1 = item({ id: 'item1', url: 'https://v.example/1.mp4', title: 'Video 1' });
  const item2 = item({ id: 'item2', url: 'https://v.example/2.mp4', title: 'Video 2' });
  w.chrome = {
    runtime: { sendMessage: async m => { if (m.action === 'media-list') return { items: [item1, item2] }; return { ok: true }; }, onMessage: { addListener: f => listeners.push(f) } },
    storage: { local: { get: async () => ({}) }, onChanged: { addListener: () => {} } },
  };
  w.eval(source('sniff.js')); w.eval(source('content.js'));
  await tick();

  const root = roots.at(-1).root;
  const initialBars = Array.from(root.querySelectorAll('.bar'));
  assert.equal(initialBars.length, 2, 'Two bars rendered for two separate videos');

  const bar1 = initialBars[0];
  const bar2 = initialBars[1];
  assert.equal(bar1.dataset.videoIdx, '0');
  assert.equal(bar2.dataset.videoIdx, '1');

  // Minimize bar1
  bar1.querySelector('.min').click();
  assert.ok(bar1.classList.contains('collapsed'), 'Bar 1 is minimized');

  // Push updated item with identical items
  listeners.forEach(f => f({ type: 'nt-media', items: [item1, item2] }));
  await tick();

  const barsAfterSame = Array.from(root.querySelectorAll('.bar'));
  assert.equal(barsAfterSame.length, 2);
  assert.equal(barsAfterSame[0], bar1, 'Bar 1 instance is preserved without re-creating DOM element');
  assert.equal(barsAfterSame[1], bar2, 'Bar 2 instance is preserved without re-creating DOM element');
  assert.ok(barsAfterSame[0].classList.contains('collapsed'), 'Collapsed state is retained after update');

  // Now simulate play state change on video 2: video 1 paused, video 2 playing
  const v1 = w.document.getElementById('v1');
  const v2 = w.document.getElementById('v2');
  Object.defineProperty(v2, 'paused', { value: false });
  Object.defineProperty(v2, 'ended', { value: false });
  Object.defineProperty(v2, 'readyState', { value: 4 });

  // Update positions and push item update
  listeners.forEach(f => f({ type: 'nt-media', items: [{ ...item1, size: 15 * MB }, item2] }));
  await tick();

  const barsAfterPlay = Array.from(root.querySelectorAll('.bar'));
  assert.equal(barsAfterPlay[0], bar1, 'Bar 1 stays bound to Video 1 despite Video 2 playing');
  assert.equal(barsAfterPlay[1], bar2, 'Bar 2 stays bound to Video 2');
  assert.ok(barsAfterPlay[0].classList.contains('collapsed'), 'Collapsed state preserved through video state changes');
});
