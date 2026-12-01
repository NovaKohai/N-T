'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const { makeBackground, tick } = require('./extension-harness.cjs');

test('Batch Grabber: cleanGrabUrl handles relative, anchors, javascript, mailto, data, blob and deduplication', () => {
  // Load content.js in a mock DOM context
  const contentCode = fs.readFileSync(path.join(__dirname, '../extension/content.js'), 'utf8');
  const mockWindow = {
    location: { href: 'https://example.com/sub/page.html' },
    addEventListener: () => {},
  };
  const mockDocument = {
    baseURI: 'https://example.com/sub/page.html',
    documentElement: {},
    addEventListener: () => {},
    querySelector: () => null,
    querySelectorAll: () => [],
  };
  const ctx = vm.createContext({
    window: mockWindow,
    document: mockDocument,
    chrome: {
      runtime: { id: 'ext-id', onMessage: { addListener: () => {} }, sendMessage: () => {} },
      storage: { local: { get: async () => ({}) }, onChanged: { addListener: () => {} } }
    },
    NeoSniff: {
      estimateBytes: () => null,
      fmtSize: () => '',
      offeredQuality: () => true,
      qualityFromHeight: () => '1080p',
      cleanTitle: s => s || '',
    },
    MutationObserver: class { observe() {} disconnect() {} },
    URL,
    Array,
    Set,
    Boolean,
    console
  });

  vm.runInContext(contentCode, ctx);
  const grabber = ctx.__ntGrabber;
  assert.ok(grabber, '__ntGrabber should be exposed on globalThis');

  // Test URL cleaning
  assert.equal(grabber.cleanGrabUrl(''), null);
  assert.equal(grabber.cleanGrabUrl('   '), null);
  assert.equal(grabber.cleanGrabUrl('#'), null);
  assert.equal(grabber.cleanGrabUrl('#heading-1'), null);
  assert.equal(grabber.cleanGrabUrl('javascript:void(0)'), null);
  assert.equal(grabber.cleanGrabUrl('javascript:alert("hello")'), null);
  assert.equal(grabber.cleanGrabUrl('mailto:support@example.com'), null);
  assert.equal(grabber.cleanGrabUrl('data:text/plain;base64,SGVsbG8='), null);
  assert.equal(grabber.cleanGrabUrl('blob:https://example.com/2b34a654-e698'), null);
  assert.equal(grabber.cleanGrabUrl('ftp://example.com/file.iso'), null);

  // Relative URLs
  assert.equal(grabber.cleanGrabUrl('file.mp4'), 'https://example.com/sub/file.mp4');
  assert.equal(grabber.cleanGrabUrl('/downloads/archive.zip'), 'https://example.com/downloads/archive.zip');
  assert.equal(grabber.cleanGrabUrl('../music/song.mp3'), 'https://example.com/music/song.mp3');

  // Hashes stripped from absolute URLs (except Mega.nz decryption keys)
  assert.equal(grabber.cleanGrabUrl('https://cdn.example.com/video.mp4#t=10'), 'https://cdn.example.com/video.mp4');
  assert.equal(grabber.cleanGrabUrl('/doc.pdf#page=3'), 'https://example.com/doc.pdf');
  assert.equal(grabber.cleanGrabUrl('https://mega.nz/file/abc123#SecretKey99'), 'https://mega.nz/file/abc123#SecretKey99');

  // Valid complete URLs
  assert.equal(grabber.cleanGrabUrl('https://example.org/setup.exe?v=2'), 'https://example.org/setup.exe?v=2');
});

test('Batch Grabber: extractPageLinks extracts and deduplicates links', () => {
  const contentCode = fs.readFileSync(path.join(__dirname, '../extension/content.js'), 'utf8');
  const anchorElements = [
    { getAttribute: attr => attr === 'href' ? '/item1.zip' : null, href: 'https://example.com/item1.zip' },
    { getAttribute: attr => attr === 'href' ? '/item1.zip' : null, href: 'https://example.com/item1.zip' }, // duplicate
    { getAttribute: attr => attr === 'href' ? '#section' : null, href: '' },
    { getAttribute: attr => attr === 'href' ? 'javascript:void(0)' : null, href: '' },
    { getAttribute: attr => attr === 'href' ? 'https://other.com/file2.tar.gz' : null, href: 'https://other.com/file2.tar.gz' },
  ];

  const ctx = vm.createContext({
    window: { location: { href: 'https://example.com/' }, addEventListener: () => {} },
    document: {
      baseURI: 'https://example.com/',
      documentElement: {},
      addEventListener: () => {},
      querySelector: () => null,
      querySelectorAll: selector => selector === 'a[href]' ? anchorElements : [],
    },
    chrome: {
      runtime: { id: 'ext-id', onMessage: { addListener: () => {} }, sendMessage: () => {} },
      storage: { local: { get: async () => ({}) }, onChanged: { addListener: () => {} } }
    },
    NeoSniff: { estimateBytes: () => null, fmtSize: () => '', offeredQuality: () => true, qualityFromHeight: () => '', cleanTitle: s => s || '' },
    MutationObserver: class { observe() {} disconnect() {} },
    URL, Array, Set, Boolean, console
  });

  vm.runInContext(contentCode, ctx);
  const links = ctx.__ntGrabber.extractPageLinks();
  assert.deepEqual(links, [
    'https://example.com/item1.zip',
    'https://other.com/file2.tar.gz'
  ]);
});

test('Batch Grabber: extractPageLinks preserves Mega.nz keys and magnet links', () => {
  const contentCode = fs.readFileSync(path.join(__dirname, '../extension/content.js'), 'utf8');
  const anchorElements = [
    { getAttribute: attr => attr === 'href' ? 'https://mega.nz/file/abc123#MySecretKey' : null, href: 'https://mega.nz/file/abc123#MySecretKey' },
    { getAttribute: attr => attr === 'href' ? 'magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567' : null, href: 'magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567' },
  ];
  const ctx = vm.createContext({
    window: { location: { href: 'https://example.com/' }, addEventListener: () => {} },
    document: {
      baseURI: 'https://example.com/',
      documentElement: {},
      addEventListener: () => {},
      querySelector: () => null,
      querySelectorAll: selector => selector === 'a[href]' ? anchorElements : [],
    },
    chrome: {
      runtime: { id: 'ext-id', onMessage: { addListener: () => {} }, sendMessage: () => {} },
      storage: { local: { get: async () => ({}) }, onChanged: { addListener: () => {} } }
    },
    NeoSniff: { estimateBytes: () => null, fmtSize: () => '', offeredQuality: () => true, qualityFromHeight: () => '', cleanTitle: s => s || '' },
    MutationObserver: class { observe() {} disconnect() {} },
    URL, Array, Set, Boolean, console
  });
  vm.runInContext(contentCode, ctx);
  const links = ctx.__ntGrabber.extractPageLinks();
  assert.deepEqual(links, [
    'https://mega.nz/file/abc123#MySecretKey',
    'magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567'
  ]);
});

test('Batch Grabber: extractPageMedia captures video, audio, image and media link URLs', () => {
  const contentCode = fs.readFileSync(path.join(__dirname, '../extension/content.js'), 'utf8');
  const videoElements = [
    { tagName: 'video', currentSrc: 'https://cdn.example.com/video1.mp4', src: '', getAttribute: () => null, querySelectorAll: () => [] }
  ];
  const audioElements = [
    { tagName: 'audio', currentSrc: '', src: 'https://cdn.example.com/track.mp3', getAttribute: () => null, querySelectorAll: () => [] }
  ];
  const imgElements = [
    { tagName: 'img', currentSrc: 'https://img.example.com/banner.png', src: '', getAttribute: attr => attr === 'srcset' ? 'https://img.example.com/banner-2x.png 2x, https://img.example.com/banner-3x.png 3x' : null, querySelectorAll: () => [] }
  ];
  const anchorElements = [
    { tagName: 'a', getAttribute: attr => attr === 'href' ? '/downloads/trailer.mkv' : null, href: 'https://example.com/downloads/trailer.mkv', querySelectorAll: () => [] },
    { tagName: 'a', getAttribute: attr => attr === 'href' ? '/about.html' : null, href: 'https://example.com/about.html', querySelectorAll: () => [] } // not media
  ];

  const ctx = vm.createContext({
    window: { location: { href: 'https://example.com/' }, addEventListener: () => {} },
    document: {
      baseURI: 'https://example.com/',
      documentElement: {},
      addEventListener: () => {},
      querySelector: () => null,
      querySelectorAll: selector => {
        if (selector.includes('video')) return videoElements;
        if (selector.includes('audio')) return audioElements;
        if (selector.includes('img')) return imgElements;
        if (selector === 'a[href]') return anchorElements;
        return [];
      },
    },
    chrome: {
      runtime: { id: 'ext-id', onMessage: { addListener: () => {} }, sendMessage: () => {} },
      storage: { local: { get: async () => ({}) }, onChanged: { addListener: () => {} } }
    },
    NeoSniff: { estimateBytes: () => null, fmtSize: () => '', offeredQuality: () => true, qualityFromHeight: () => '', cleanTitle: s => s || '' },
    MutationObserver: class { observe() {} disconnect() {} },
    URL, Array, Set, Boolean, console
  });

  vm.runInContext(contentCode, ctx);
  const media = ctx.__ntGrabber.extractPageMedia();
  assert.ok(media.includes('https://cdn.example.com/video1.mp4'));
  assert.ok(media.includes('https://cdn.example.com/track.mp3'));
  assert.ok(media.includes('https://img.example.com/banner.png'));
  assert.ok(media.includes('https://img.example.com/banner-2x.png'));
  assert.ok(media.includes('https://img.example.com/banner-3x.png'));
  assert.ok(media.includes('https://example.com/downloads/trailer.mkv'));
  assert.ok(!media.includes('https://example.com/about.html'));
});

test('Batch Grabber: background chunks large link sets into batches of 150 items with cookies (when enabled) and referer', async () => {
  const nativeFrames = [];
  const b = makeBackground({
    settings: { cookiesEnabled: true },
    granted: true,
    nativeReply: req => {
      nativeFrames.push(req);
      return { ok: true, count: req.urls ? req.urls.length : 1 };
    }
  });

  // Mock 350 links
  const totalItems = 350;
  const mockLinks = [];
  for (let i = 0; i < totalItems; i++) {
    mockLinks.push(`https://files.example.com/asset_${i}.bin`);
  }

  // Intercept chrome.tabs.sendMessage to reply with mockLinks
  b.chrome.tabs.sendMessage = (tabId, msg, cb) => {
    if (msg.action === 'grab-links') {
      cb({ links: mockLinks, pageUrl: 'https://files.example.com/list' });
    }
  };

  await b.hooks.install();
  await b.hooks.menu({ menuItemId: 'all-links', pageUrl: 'https://files.example.com/list' }, { id: 1, url: 'https://files.example.com/list' });

  // Filter nativeFrames for batch-chunk actions
  const chunkFrames = nativeFrames.filter(f => f.action === 'batch-chunk');
  assert.equal(chunkFrames.length, 3, '350 items should be split into 3 chunks of 150 (150, 150, 50)');

  // Chunk 0
  assert.equal(chunkFrames[0].chunkIndex, 0);
  assert.equal(chunkFrames[0].totalChunks, 3);
  assert.equal(chunkFrames[0].isLastChunk, false);
  assert.equal(chunkFrames[0].urls.length, 150);
  assert.equal(chunkFrames[0].referer, 'https://files.example.com/list');
  assert.equal(chunkFrames[0].cookie, 'a=b');

  // Chunk 1
  assert.equal(chunkFrames[1].chunkIndex, 1);
  assert.equal(chunkFrames[1].totalChunks, 3);
  assert.equal(chunkFrames[1].isLastChunk, false);
  assert.equal(chunkFrames[1].urls.length, 150);
  assert.equal(chunkFrames[1].batchId, chunkFrames[0].batchId, 'batchId must match across chunks');

  // Chunk 2 (last)
  assert.equal(chunkFrames[2].chunkIndex, 2);
  assert.equal(chunkFrames[2].totalChunks, 3);
  assert.equal(chunkFrames[2].isLastChunk, true);
  assert.equal(chunkFrames[2].urls.length, 50);
  assert.equal(chunkFrames[2].batchId, chunkFrames[0].batchId);

  // Status check
  assert.match(b.local.status, /Sent 350 link\(s\) to N&T/);
});

test('Batch Grabber: byte budget prevents >64KiB frames, cookiesEnabled=false omits cookies, incognito ignored, worker validates paths', async () => {
  const framesNoCookie = [];
  const bNoCookie = makeBackground({
    settings: { cookiesEnabled: false },
    granted: true,
    nativeReply: req => { framesNoCookie.push(req); return { ok: true, count: req.urls?.length || 1 }; }
  });
  bNoCookie.chrome.tabs.sendMessage = (tabId, msg, cb) => cb({ links: ['https://files.example.com/a.zip'], pageUrl: 'https://files.example.com/' });
  await bNoCookie.hooks.install();
  await bNoCookie.hooks.menu({ menuItemId: 'all-links', pageUrl: 'https://files.example.com/' }, { id: 1, url: 'https://files.example.com/' });
  const c0 = framesNoCookie.find(f => f.action === 'batch-chunk');
  assert.ok(c0 && c0.cookie === '', 'cookiesEnabled=false must not send cookies in batch chunks');

  // Oversized URL list stays under 65536 bytes per chunk
  const longFrames = [];
  const bLong = makeBackground({
    settings: { cookiesEnabled: true },
    granted: true,
    nativeReply: req => { longFrames.push(req); return { ok: true, count: req.urls?.length || 1 }; }
  });
  const longLinks = Array.from({ length: 140 }, (_, i) => `https://cdn.example.com/${'segment/'.repeat(60)}file_${i}.bin`);
  bLong.chrome.tabs.sendMessage = (tabId, msg, cb) => cb({ links: longLinks, pageUrl: 'https://cdn.example.com/' });
  await bLong.hooks.install();
  await bLong.hooks.menu({ menuItemId: 'all-links', pageUrl: 'https://cdn.example.com/' }, { id: 1, url: 'https://cdn.example.com/' });
  const longChunks = longFrames.filter(f => f.action === 'batch-chunk');
  assert.ok(longChunks.length > 1, 'Huge URLs split into multiple byte-bounded chunks');
  for (const ch of longChunks) {
    assert.ok(Buffer.byteLength(JSON.stringify(ch), 'utf8') < 65536, 'Every serialized chunk stays below 64 KiB');
  }

  // Incognito context menu rejected without calling tabs/native
  await bNoCookie.hooks.menu({ menuItemId: 'all-links', pageUrl: 'https://files.example.com/' }, { id: 2, incognito: true, url: 'https://files.example.com/' });
  assert.match(bNoCookie.local.status, /Incognito/);

  // Worker path traversal and malformed URI protection
  let workerSource = fs.readFileSync(path.join(__dirname, '../worker/index.js'), 'utf8');
  workerSource = workerSource.replace(/^export\s+default\s+/m, 'const workerDefault = ');
  const wCtx = vm.createContext({
    URL, Request, Response, Object, Array, String, RegExp, encodeURIComponent, decodeURIComponent,
    exports: {}
  });
  vm.runInContext(workerSource + '\nexports.worker = workerDefault;', wCtx);
  const worker = wCtx.exports.worker;
  const badPct = await worker.fetch(new Request('https://n-t.example/updates/%ZZ.msi'), { ASSETS: { fetch: async () => new Response('', { status: 404 }) } });
  assert.equal(badPct.status, 400);
  const badTrav = await worker.fetch(new Request('https://n-t.example/updates/..%2Fevil.msi'), { ASSETS: { fetch: async () => new Response('', { status: 404 }) } });
  assert.equal(badTrav.status, 400);
  const redir = await worker.fetch(new Request('https://n-t.example/updates/N&T-Setup.msi'), {
    ASSETS: { fetch: async () => new Response(JSON.stringify({ tag_name: 'v1.4.7', assets: [{ name: 'N&T-Setup-1.4.7.msi' }] }), { status: 200 }) }
  });
  assert.equal(redir.status, 302);
  assert.equal(redir.headers.get('location'), 'https://github.com/NovaKohai/N-T/releases/download/v1.4.7/N.T-Setup-1.4.7.msi');
});

test('YouTube MP3 quality option, file naming, badge label, and native request payload', async () => {
  const { source } = require('./extension-harness.cjs');
  const sniff = require('../extension/sniff.js');
  assert.match(source('content.js'), /quality=mp3/, 'content.js exposes MP3 quality option');
  assert.match(source('popup.js'), /quality=mp3/, 'popup.js exposes MP3 quality option');

  const ytItem = {
    id: 'https://www.youtube.com/watch?v=abc123',
    url: 'https://www.youtube.com/watch?v=abc123',
    kind: 'video',
    track: 'file',
    quality: '1080p',
    mime: 'video/mp4',
    source: 'dom'
  };
  assert.equal(sniff.suggestedName(ytItem, 'Track Title - YouTube', 'quality=mp3'), 'Track Title.mp3');
  assert.equal(sniff.suggestedName(ytItem, 'Track Title - YouTube', 'quality=audio'), 'Track Title.m4a');
  assert.equal(sniff.qualityBadgeInfo(ytItem, 'quality=mp3').label, 'MP3');

  const frames = [];
  const bg = makeBackground({
    nativeReply: req => { frames.push(req); return { ok: true, id: 'mp3-1' }; },
    sessionData: {
      'neodm.media.7': { page: 'https://www.youtube.com/watch?v=abc123', items: [ytItem] }
    }
  });
  const res = await bg.message({
    action: 'popup-download',
    tab: { id: 7, url: 'https://www.youtube.com/watch?v=abc123', title: 'My Song - YouTube' },
    id: ytItem.id,
    quality: 'quality=mp3'
  });
  assert.equal(res.ok, true);
  assert.equal(frames[0].url, 'https://www.youtube.com/watch?v=abc123#quality=mp3');
  assert.equal(frames[0].fileName, 'My Song.mp3');
});
