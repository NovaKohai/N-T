/* NeoDM media ribbon. Renders the tab's media list (kept by the service worker) in a closed shadow root. */
(() => {
  if (globalThis.__ntRibbon || globalThis.__neodmRibbon) return;
  // Shared helpers; sniff.js is injected first (manifest content_scripts) and is also used by the popup and worker.
  const { estimateBytes, offeredQuality, qualityFromHeight } = NeoSniff;
  const MAX_DOM = 50, SCAN_MS = 400;
  let items = [], dismissedFor = '', enabled = true, host = null, root = null, timer = null, lastDom = '';
  let currentVideos = [], resizeObs = null;
  const sending = new Set(), states = new Map(); // id -> {text, ok}
  const selectedQualities = new Map(); // id -> quality value
  const customOffsets = new Map(); // videoIdx -> { dx, dy } or { fixed: true, left, top }
  const events = ['loadedmetadata', 'loadstart', 'play'];
  let obs = null;

  function isAlive() {
    try {
      if (typeof chrome === 'undefined' || !chrome?.runtime) return false;
      if ('id' in chrome.runtime) return Boolean(chrome.runtime.id);
      return typeof chrome.runtime.sendMessage === 'function';
    } catch {
      return false;
    }
  }

  function getAllVideos() {
    const out = [];
    try {
      const main = document.querySelector('.html5-main-video') || document.querySelector('#movie_player video') || document.querySelector('video.video-stream');
      if (main) out.push(main);
      const nl = document.querySelectorAll('video');
      for (let i = 0; i < nl.length && out.length < MAX_DOM; i++) {
        const v = nl[i];
        if (v !== main) out.push(v);
      }
      return out;
    } catch {
      return Array.from(document.querySelectorAll('video')).slice(0, MAX_DOM);
    }
  }

  const assignedVideoMap = new Map(); // item.id -> video element

  function findVideoElement(item, videos = getAllVideos()) {
    try {
      if (!videos.length) return null;
      if (item?.id && assignedVideoMap.has(item.id)) {
        const prev = assignedVideoMap.get(item.id);
        if (prev && prev.isConnected && videos.includes(prev)) {
          return prev;
        }
      }
      if (item?.url || item?.rawUrl) {
        for (const v of videos) {
          if (v.currentSrc === item.url || v.src === item.url || v.currentSrc === item.rawUrl || v.src === item.rawUrl) {
            if (item?.id) assignedVideoMap.set(item.id, v);
            return v;
          }
          const sources = v.querySelectorAll('source');
          for (let i = 0; i < sources.length; i++) {
            const s = sources[i];
            if (s.src === item.url || s.src === item.rawUrl) {
              if (item?.id) assignedVideoMap.set(item.id, v);
              return v;
            }
          }
        }
      }
      if (videos.length === 1) {
        if (item?.id) assignedVideoMap.set(item.id, videos[0]);
        return videos[0];
      }
      const hovered = videos.find(v => {
        try { return v.matches(':hover') || (v.parentElement && v.parentElement.matches(':hover')); } catch { return false; }
      });
      if (hovered) {
        if (item?.id) assignedVideoMap.set(item.id, hovered);
        return hovered;
      }
      const playing = videos.find(v => !v.paused && !v.ended && v.readyState > 1);
      if (playing) {
        if (item?.id) assignedVideoMap.set(item.id, playing);
        return playing;
      }
      const winW = window.innerWidth || document.documentElement?.clientWidth || 0;
      const winH = window.innerHeight || document.documentElement?.clientHeight || 0;
      const inViewport = videos.find(v => {
        try {
          const r = v.getBoundingClientRect();
          return r.width > 50 && r.height > 50 && r.bottom > 50 && r.top < winH - 50 && r.right > 50 && r.left < winW - 50;
        } catch { return false; }
      });
      if (inViewport) {
        if (item?.id) assignedVideoMap.set(item.id, inViewport);
        return inViewport;
      }
      const best = videos.reduce((b, v) => ((v.videoHeight * v.videoWidth) > ((b?.videoHeight || 0) * (b?.videoWidth || 0)) ? v : best), null);
      if (best && item?.id) assignedVideoMap.set(item.id, best);
      return best;
    } catch {
      return null;
    }
  }

  function groupItemsByVideo(itemList) {
    const videos = getAllVideos();
    if (!videos.length) return [{ video: null, items: [...itemList] }];
    if (videos.length === 1) return [{ video: videos[0], items: [...itemList] }];
    const map = new Map(), unassigned = [];
    for (const i of itemList) {
      const v = findVideoElement(i, videos);
      if (v) {
        if (!map.has(v)) map.set(v, []);
        map.get(v).push(i);
      } else {
        unassigned.push(i);
      }
    }
    const groups = [];
    for (const v of videos) {
      if (map.has(v)) {
        groups.push({ video: v, items: map.get(v) });
      }
    }
    if (unassigned.length > 0) {
      if (groups.length > 0) groups[0].items.push(...unassigned);
      else groups.push({ video: videos[0], items: unassigned });
    }
    return groups;
  }

  function resolveQuality(i, video) {
    if (i?.quality && i.quality !== 'HLS') return i.quality;
    const v = video || findVideoElement(i);
    if (v && v.videoHeight > 0) return qualityFromHeight(v.videoHeight);
    return '';
  }

  // Row policy: standard video resolutions (480p up to 4K/8K) are offered; groups without these keep their rows.
  function offeredRows(items, video) {
    const inRange = items.filter(i => offeredQuality(resolveQuality(i, video)));
    return inRange.length > 0 ? inRange : items;
  }

  /** Display title: shared site-suffix cleanup plus surrounding quotes. */
  const cleanTitle = raw => NeoSniff.cleanTitle(raw).replace(/^["'«“\s]+|["'»”\s]+$/g, '').trim();

  function getDocTitle() {
    try {
      const og = document.querySelector('meta[property="og:title"], meta[name="og:title"]')?.getAttribute('content');
      if (og && og.trim()) return cleanTitle(og);
      const tw = document.querySelector('meta[name="twitter:title"], meta[property="twitter:title"]')?.getAttribute('content');
      if (tw && tw.trim()) return cleanTitle(tw);
    } catch {}
    const h1 = document.querySelector('h1');
    if (h1 && h1.textContent.trim()) return cleanTitle(h1.textContent);
    if (document.title && document.title.trim()) {
      const cleaned = cleanTitle(document.title);
      if (cleaned) return cleaned;
    }
    return '';
  }

  function resolveTitle(i, video, cachedDocTitle) {
    if (i?.title && String(i.title).trim()) return cleanTitle(i.title);

    const v = video || (i ? findVideoElement(i) : null);
    if (v) {
      const vt = v.getAttribute('title') || v.getAttribute('aria-label');
      if (vt && vt.trim() && !/^(?:twitch\s+)?video\s+player$|^html5\s+(?:video\s+)?player$|^media\s+player$/i.test(vt.trim())) {
        return cleanTitle(vt);
      }
    }

    const docT = cachedDocTitle !== undefined ? cachedDocTitle : getDocTitle();
    if (docT) return docT;

    if (i?.url) {
      try {
        const pathname = new URL(i.url).pathname;
        let filename = decodeURIComponent(pathname.split('/').pop() || '');
        filename = filename.replace(/\.[a-z0-9]{2,5}$/i, '');
        if (filename && filename.length > 2 && !/^videoplayback|master|playlist|index|manifest|chunk|seg/i.test(filename)) {
          return filename.replace(/[-_+]/g, ' ').trim();
        }
      } catch {}
    }

    return '';
  }

  function estimateSizeFromVideo(i, video) {
    if (i?.size && i.size > 0) return i.size;
    if (i?.estimatedSize && i.estimatedSize > 0) return i.estimatedSize;
    const v = video || findVideoElement(i);
    const dur = (v && Number.isFinite(v.duration) && v.duration > 0) ? v.duration : (i?.duration || 0);
    if (dur <= 0) return 0;
    const h = (v && v.videoHeight) || (i?.height) || (i?.quality ? parseInt(i.quality, 10) : 0) || 720;
    return estimateBytes(dur, h, i?.kind === 'audio' || i?.track === 'audio-only');
  }

  const label = (i, video) => NeoSniff.describeItem(i, resolveQuality(i, video), estimateSizeFromVideo(i, video));

  let rafScheduled = false;
  function scheduleUpdatePositions() {
    if (rafScheduled) return;
    rafScheduled = true;
    requestAnimationFrame(() => {
      rafScheduled = false;
      updatePositions();
    });
  }

  function updatePositions() {
    if (!root || !host) return;
    const bars = root.querySelectorAll('.bar');
    if (!bars.length) return;

    // Phase 1: Batch all layout reads first (zero reflow thrashing)
    const winW = window.innerWidth || document.documentElement?.clientWidth || 0;
    const winH = window.innerHeight || document.documentElement?.clientHeight || 0;
    const plans = [];

    for (let i = 0; i < bars.length; i++) {
      const bar = bars[i];
      const idx = parseInt(bar.dataset.videoIdx, 10);
      const video = currentVideos[idx] || bar._video;
      const custom = bar._customOffset || customOffsets.get(idx);

      let rect = null;
      if (video && video.isConnected) {
        try { rect = video.getBoundingClientRect(); } catch {}
      }
      const barW = bar.offsetWidth || 312;
      const barH = bar.offsetHeight || 42;
      plans.push({ bar, video, custom, rect, barW, barH });
    }

    // Phase 2: Compute target geometry & apply DOM writes only when changed
    for (let i = 0; i < plans.length; i++) {
      const { bar, video, custom, rect, barW, barH } = plans[i];
      let mode = 'hide', docked = false, onVideo = false;
      let left = '', top = '', right = '', bottom = '';

      if (!video || !video.isConnected) {
        if (custom && custom.fixed) {
          mode = 'block'; docked = true;
          top = custom.top + 'px'; left = custom.left + 'px';
        } else if (!video) {
          mode = 'block'; docked = true;
          bottom = '16px'; right = '16px';
        }
      } else if (!rect || (rect.width === 0 && rect.height === 0)) {
        if (custom && custom.fixed) {
          mode = 'block'; docked = true;
          top = custom.top + 'px'; left = custom.left + 'px';
        }
      } else if (!(rect.bottom < 40 || rect.top > winH - 40 || rect.right < 40 || rect.left > winW - 40)) {
        mode = 'block'; onVideo = true;
        if (custom && typeof custom.dx === 'number' && typeof custom.dy === 'number') {
          left = Math.max(8, Math.min(winW - barW - 8, rect.left + custom.dx)) + 'px';
          top = Math.max(8, Math.min(winH - barH - 8, rect.top + custom.dy)) + 'px';
        } else {
          top = Math.max(8, Math.min(winH - 60, rect.top + 8)) + 'px';
          right = Math.max(8, Math.min(winW - 60, (winW - rect.right) + 8)) + 'px';
        }
      }

      const sig = `${mode}|${docked}|${onVideo}|${left}|${top}|${right}|${bottom}`;
      if (bar._posSig === sig) continue;
      bar._posSig = sig;

      bar.style.display = mode === 'block' ? 'block' : 'none';
      if (mode === 'block') {
        if (docked) { bar.classList.add('docked'); bar.classList.remove('on-video'); }
        else if (onVideo) { bar.classList.add('on-video'); bar.classList.remove('docked'); }
        bar.style.left = left;
        bar.style.top = top;
        bar.style.right = right;
        bar.style.bottom = bottom;
      }
    }
  }

  function onFullscreenChange() {
    if (!host) return;
    const fs = document.fullscreenElement || document.webkitFullscreenElement || document.mozFullScreenElement;
    const target = fs || document.documentElement;
    if (host.parentElement !== target) {
      try { target.append(host); } catch {}
    }
    updatePositions();
  }

  function build() {
    host = document.createElement('div');
    host.id = 'nt-media-ribbon';
    host.setAttribute('data-neodm-ribbon', '');
    host.setAttribute('data-nt-ribbon', '');
    host.style.cssText = 'all:initial!important;position:fixed!important;inset:0!important;width:100vw!important;height:100vh!important;pointer-events:none!important;z-index:2147483647!important;overflow:visible!important;';
    root = host.attachShadow({ mode: 'closed' });

    const style = document.createElement('style');
    style.textContent = `*,*::before,*::after{box-sizing:border-box;}
.bar{font:13px/1.35 'Segoe UI Variable Text','Segoe UI',system-ui,-apple-system,sans-serif;color:#eef2f5;background:#171b1e;border:1px solid #2c343c;border-radius:9px;box-shadow:0 12px 28px -4px rgba(0,0,0,0.55),0 2px 8px rgba(0,0,0,0.3);width:312px;max-width:calc(100vw - 16px);overflow:hidden;pointer-events:auto;animation:ndm-in .18s cubic-bezier(.16,1,.3,1);transition:opacity .18s cubic-bezier(.16,1,.3,1),transform .18s cubic-bezier(.16,1,.3,1),box-shadow .18s ease;}
@keyframes ndm-in{from{opacity:0;transform:translateY(-6px) scale(0.98)}to{opacity:1;transform:translateY(0) scale(1)}}
@media (prefers-reduced-motion:reduce){.bar{animation:none}.bar,.min,.x,.act-btn,.dl{transition:none}}
.bar.dragging{box-shadow:0 16px 36px -4px rgba(0,0,0,0.65),0 4px 12px rgba(0,0,0,0.35);transform:scale(1.01);transition:none;}
.bar.docked{position:absolute;right:16px;bottom:16px;}
.bar.on-video{position:absolute;}
.bar.collapsed{width:auto;min-width:136px;border-radius:999px;}
.bar.collapsed .rows{display:none}
.head{display:flex;align-items:center;justify-content:space-between;gap:8px;padding:6px 10px;background:#1f252a;border-bottom:1px solid #2c343c;font-weight:600;font-size:12px;letter-spacing:.3px;color:#47b5ac;user-select:none;cursor:grab;touch-action:none;}
.bar.collapsed .head{border-bottom:none;padding:5px 10px;}
.brand{display:flex;align-items:center;gap:6px;flex:1;min-width:0}
.brand span{color:#47b5ac;font-weight:700;letter-spacing:0.3px;font-size:12px}
.ico{display:inline-block;vertical-align:middle;color:#47b5ac;flex-shrink:0}
.grip{display:inline-block;color:#9ba5b0;flex-shrink:0;opacity:.7;margin-right:1px;}
.actions{display:flex;align-items:center;gap:2px;flex-shrink:0}
.min,.x,.act-btn{all:unset;cursor:pointer;display:inline-flex;align-items:center;justify-content:center;width:26px;height:26px;border-radius:6px;font-size:13px;line-height:1;color:#9ba5b0;transition:background .15s,color .15s}
.min:hover,.min:focus-visible,.x:hover,.x:focus-visible,.act-btn:hover,.act-btn:focus-visible{background:rgba(255,255,255,0.1);color:#ffffff}
.min:focus-visible,.x:focus-visible,.act-btn:focus-visible,.dl:focus-visible,.quality-select:focus-visible{outline:2px solid #47b5ac;outline-offset:2px}
.rows{max-height:220px;overflow-y:auto;overflow-x:hidden;overscroll-behavior:contain;scrollbar-width:thin;scrollbar-color:#3a444e transparent;}
.rows::-webkit-scrollbar{width:4px}
.rows::-webkit-scrollbar-track{background:transparent}
.rows::-webkit-scrollbar-thumb{background:#3a444e;border-radius:3px}
.rows::-webkit-scrollbar-thumb:hover{background:#52606d}
.row{display:flex;flex-direction:column;align-items:stretch;gap:7px;padding:9px 11px;transition:background .15s}
.row:hover{background:rgba(255,255,255,0.035)}
.row+.row{border-top:1px solid #262d34}
.info{display:flex;flex-direction:column;gap:3px;min-width:0}
.row-head{display:flex;align-items:center;gap:6px;min-width:0}
.t{flex:1;min-width:0;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;font-weight:600;font-size:12.5px;line-height:1.3;color:#eef2f5}
.s{font-size:11.5px;line-height:1.25;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;color:#9ba5b0;font-variant-numeric:tabular-nums;}
.s.err{color:#f87171}
.s.ok{color:#4ade80}
.row-actions{display:flex;align-items:center;justify-content:flex-end;gap:8px;min-width:0}
.dl{all:unset;cursor:pointer;display:inline-flex;align-items:center;justify-content:center;white-space:nowrap;background:#0d7b73;color:#ffffff;font-weight:600;font-size:12px;padding:5px 11px;min-height:28px;border-radius:6px;border:1px solid rgba(255,255,255,0.12);transition:background .15s,transform .1s;flex-shrink:0}
.dl:hover:not([disabled]),.dl:focus-visible:not([disabled]){background:#0a6660;transform:translateY(-1px)}
.dl:active:not([disabled]){transform:translateY(0)}
.dl[disabled]{opacity:.6;cursor:default}
.sub .dl,.sub-dl{background:#2c343c}
.sub .dl:hover:not([disabled]),.sub-dl:hover:not([disabled]){background:#39434d}
.sub-divider{display:flex;align-items:center;gap:6px;padding:6px 11px 4px;font-size:11px;font-weight:600;letter-spacing:.04em;text-transform:uppercase;color:#9ba5b0;border-top:1px solid #2c343c;background:#1f252a}
.sub-divider svg{color:#47b5ac}
.sub-row{background:rgba(255,255,255,0.015)}
.q-badge{display:inline-flex;align-items:center;justify-content:center;font-size:11px;font-weight:700;line-height:1.1;padding:2px 6px;border-radius:4px;letter-spacing:0.25px;text-transform:uppercase;flex-shrink:0;font-variant-numeric:tabular-nums;}
.q-4k{background:rgba(245,158,11,0.2);color:#fbbf24;border:1px solid rgba(245,158,11,0.38);}
.q-2k{background:rgba(56,189,248,0.18);color:#38bdf8;border:1px solid rgba(56,189,248,0.36);}
.q-1080p{background:rgba(71,181,172,0.2);color:#47b5ac;border:1px solid rgba(71,181,172,0.38);}
.q-720p{background:rgba(96,165,250,0.18);color:#60a5fa;border:1px solid rgba(96,165,250,0.36);}
.q-sd{background:rgba(148,163,184,0.18);color:#cbd5e1;border:1px solid rgba(148,163,184,0.32);}
.q-audio{background:rgba(74,222,128,0.18);color:#4ade80;border:1px solid rgba(74,222,128,0.36);}
.q-sub{background:rgba(148,163,184,0.18);color:#cbd5e1;border:1px solid rgba(148,163,184,0.32);}
.q-stream{background:rgba(251,146,60,0.18);color:#fb923c;border:1px solid rgba(251,146,60,0.36);}
.q-def{background:rgba(148,163,184,0.16);color:#9ba5b0;border:1px solid #2c343c;}
.quality-select{font:inherit;font-size:12px;font-weight:600;color:#eef2f5;background:#262d34;border:1px solid #38424c;border-radius:5px;padding:4px 7px;margin-right:auto;min-width:0;max-width:155px;cursor:pointer;}
.quality-select option{background:#171b1e;color:#eef2f5;}`;

    root.append(style);
    const container = document.fullscreenElement || document.documentElement;
    container.append(host);
  }

  function disposeUi() {
    if (root) {
      for (const bar of Array.from(root.querySelectorAll('.bar'))) {
        if (bar._cleanup) { try { bar._cleanup(); } catch {} bar._cleanup = null; }
      }
    }
    host?.remove();
    host = null;
    root = null;
    currentVideos = [];
    if (resizeObs) {
      try { resizeObs.disconnect(); } catch {}
      resizeObs = null;
    }
  }

  function renderRows(rows, group) {
    const frag = document.createDocumentFragment();
    const nonSubtitles = group.items.filter(i => !i.isSubtitle && i.kind !== 'subtitle');
    const subtitles = group.items.filter(i => i.isSubtitle || i.kind === 'subtitle');
    const ordered = [...offeredRows(nonSubtitles.length > 0 ? nonSubtitles : group.items, group.video)].sort((a, b) => (b.complete - a.complete));
    const docTitle = getDocTitle();

    for (const i of ordered) {
      const row = document.createElement('div');
      row.className = 'row' + (i.complete ? '' : ' sub');
      row.dataset.id = i.id;

      const info = document.createElement('div');
      info.className = 'info';

      const itemTitle = resolveTitle(i, group.video, docTitle);
      const resolvedQ = resolveQuality(i, group.video);
      const meta = label(i, group.video);
      const st = states.get(i.id);

      const qInfo = NeoSniff.qualityBadgeInfo ? NeoSniff.qualityBadgeInfo(i, selectedQualities.get(i.id) || resolvedQ) : null;
      const badge = document.createElement('span');
      badge.className = `q-badge ${qInfo ? qInfo.cls : 'q-def'}`;
      badge.textContent = qInfo ? qInfo.label : (resolvedQ || (i.kind === 'audio' ? 'AUDIO' : 'VIDEO'));

      const rowHead = document.createElement('div');
      rowHead.className = 'row-head';
      const t = document.createElement('div');
      t.className = 't';
      const s = document.createElement('div');
      s.className = 's' + (st ? (st.ok ? ' ok' : ' err') : '');

      const baseStatusText = itemTitle
        ? (i.complete ? meta : `${meta} · not a complete video`)
        : (i.complete ? 'Complete file' : 'Partial stream: not a complete video');
      const fullStatusText = itemTitle
        ? (st ? `${meta} · ${st.text}` : baseStatusText)
        : (st ? st.text : baseStatusText);

      if (itemTitle) {
        t.textContent = itemTitle;
        t.title = itemTitle + (i.url ? '\n' + i.url : '');
      } else {
        t.textContent = meta;
        t.title = i.url;
      }
      s.textContent = fullStatusText;
      rowHead.append(badge, t);
      info.append(rowHead, s);

      const rowActions = document.createElement('div');
      rowActions.className = 'row-actions';

      const isYt = /(^|\.)youtube\.com/i.test(i.url) || /(^|\.)youtu\.be/i.test(i.url);
      let selectedQuality = selectedQualities.get(i.id) || '';
      if (isYt) {
        const sel = document.createElement('select');
        sel.className = 'quality-select';
        sel.setAttribute('aria-label', 'Select video quality');
        const opts = [
          { val: '', label: '1080p FHD (Best)' },
          { val: 'quality=720p', label: '720p HD' },
          { val: 'quality=480p', label: '480p SD' },
          { val: 'quality=audio', label: 'Audio only (M4A)' },
          { val: 'quality=mp3', label: 'Audio only (MP3)' }
        ];
        for (const o of opts) {
          const opt = document.createElement('option');
          opt.value = o.val;
          opt.textContent = o.label;
          sel.append(opt);
        }
        sel.value = selectedQuality;
        sel.onchange = () => {
          selectedQuality = sel.value;
          selectedQualities.set(i.id, selectedQuality);
          const nextQ = NeoSniff.qualityBadgeInfo ? NeoSniff.qualityBadgeInfo(i, selectedQuality || resolvedQ) : null;
          if (nextQ) {
            badge.className = `q-badge ${nextQ.cls}`;
            badge.textContent = nextQ.label;
          }
        };
        sel.addEventListener('click', e => e.stopPropagation());
        rowActions.append(sel);
      }

      const b = document.createElement('button');
      b.className = 'dl';
      b.type = 'button';
      b.textContent = sending.has(i.id) ? 'Waiting for N&T\u2026' : st?.ok ? 'Sent' : 'Download with N&T';
      b.disabled = sending.has(i.id) || !!st?.ok;
      b.addEventListener('click', () => download(i, selectedQualities.get(i.id) ?? selectedQuality));
      rowActions.append(b);

      row._btn = b;
      row._status = s;
      row._hasTitle = !!itemTitle;
      row._meta = meta;
      row._baseStatusText = baseStatusText;

      row.append(info, rowActions);
      frag.append(row);
    }

    if (subtitles.length > 0 && nonSubtitles.length > 0) {
      const subDivider = document.createElement('div');
      subDivider.className = 'sub-divider';
      subDivider.innerHTML = '<svg viewBox="0 0 24 24" width="12" height="12" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round"><rect x="3" y="5" width="18" height="14" rx="2"/><path d="M7 15h4M15 15h2M7 11h2M13 11h4"/></svg><span>Subtitles</span>';
      frag.append(subDivider);
      for (const sub of subtitles) {
        const row = document.createElement('div');
        row.className = 'row sub-row';
        row.dataset.id = sub.id;
        const info = document.createElement('div');
        info.className = 'info';
        const t = document.createElement('div');
        t.className = 't';
        const s = document.createElement('div');
        s.className = 's';
        const subTitle = resolveTitle(sub, group.video, docTitle) || sub.title || 'Subtitles';
        t.textContent = subTitle;
        t.title = subTitle + (sub.url ? '\n' + sub.url : '');
        const ext = NeoSniff.extensionFor(sub);
        const subBase = `${ext.replace('.', '').toUpperCase()} · ${NeoSniff.fmtSize(sub.size) || 'Ready'}`;
        const subSt = states.get(sub.id);
        s.className = 's' + (subSt ? (subSt.ok ? ' ok' : ' err') : '');
        s.textContent = subSt ? `${subBase} · ${subSt.text}` : subBase;
        info.append(t, s);
        const rowActions = document.createElement('div');
        rowActions.className = 'row-actions';
        const b = document.createElement('button');
        b.className = 'dl sub-dl';
        b.type = 'button';
        b.textContent = sending.has(sub.id) ? 'Waiting for N&T\u2026' : subSt?.ok ? 'Sent' : 'Download with N&T';
        b.disabled = sending.has(sub.id) || !!subSt?.ok;
        b.addEventListener('click', () => download(sub));
        rowActions.append(b);
        row._btn = b;
        row._status = s;
        row._hasTitle = true;
        row._meta = subBase;
        row._baseStatusText = subBase;
        row.append(info, rowActions);
        frag.append(row);
      }
    }

    rows.replaceChildren(frag);
  }

  /** Fast in-place update of button & status text without recreating rows or wiping select choices. */
  function syncRowState(itemId) {
    if (!root) return false;
    let updated = false;
    const rows = root.querySelectorAll('.row');
    const st = states.get(itemId);
    const isSending = sending.has(itemId);
    for (let i = 0; i < rows.length; i++) {
      const row = rows[i];
      if (row.dataset.id !== itemId || !row._btn || !row._status) continue;
      updated = true;
      row._btn.textContent = isSending ? 'Waiting for N&T\u2026' : st?.ok ? 'Sent' : 'Download with N&T';
      row._btn.disabled = isSending || !!st?.ok;
      row._status.className = 's' + (st ? (st.ok ? ' ok' : ' err') : '');
      row._status.textContent = st
        ? (row._hasTitle ? `${row._meta} · ${st.text}` : st.text)
        : row._baseStatusText;
    }
    return updated;
  }

  function attachVideoListeners(bar, group) {
    if (bar._cleanup) {
      try { bar._cleanup(); } catch {}
      bar._cleanup = null;
    }
    bar._video = group.video;
    if (!group.video) return;

    const v = group.video;
    const playerContainer = (v && typeof v.closest === 'function' ? v.closest('#movie_player, .html5-video-player, [data-testid="videoPlayer"], .video-player') : null) || (v.parentElement && v.parentElement.querySelectorAll('video').length === 1 ? v.parentElement : v);
    let fadeTimer = null;

    const setVisible = (hovered) => {
      if (fadeTimer) { clearTimeout(fadeTimer); fadeTimer = null; }
      if (hovered) {
        bar.style.opacity = '1';
      } else {
        fadeTimer = setTimeout(() => {
          let isStillHovered = false;
          try {
            isStillHovered = bar.matches(':hover') || (playerContainer && playerContainer.matches(':hover')) || (v && v.matches(':hover'));
          } catch {}
          if (isStillHovered) {
            bar.style.opacity = '1';
          } else {
            bar.style.opacity = (v && !v.paused) ? '0.68' : '0.94';
          }
        }, 300);
      }
    };

    const onEnter = () => setVisible(true);
    const onLeave = () => setVisible(false);

    const attachHover = (el) => {
      if (!el) return;
      try {
        el.addEventListener('pointerenter', onEnter, { passive: true });
        el.addEventListener('pointerleave', onLeave, { passive: true });
      } catch {
        el.addEventListener('mouseenter', onEnter, { passive: true });
        el.addEventListener('mouseleave', onLeave, { passive: true });
      }
    };
    const detachHover = (el) => {
      if (!el) return;
      try {
        el.removeEventListener('pointerenter', onEnter);
        el.removeEventListener('pointerleave', onLeave);
        el.removeEventListener('mouseenter', onEnter);
        el.removeEventListener('mouseleave', onLeave);
      } catch {}
    };

    attachHover(playerContainer);
    if (playerContainer !== v) attachHover(v);
    attachHover(bar);

    const onPlay = () => setVisible(false);
    const onPause = () => setVisible(true);
    v.addEventListener('play', onPlay, { passive: true });
    v.addEventListener('pause', onPause, { passive: true });

    bar.addEventListener('focusin', onEnter);
    bar.addEventListener('focusout', onLeave);

    bar._cleanup = () => {
      if (fadeTimer) { clearTimeout(fadeTimer); fadeTimer = null; }
      detachHover(playerContainer);
      if (playerContainer !== v) detachHover(v);
      detachHover(bar);
      try {
        v.removeEventListener('play', onPlay);
        v.removeEventListener('pause', onPause);
        bar.removeEventListener('focusin', onEnter);
        bar.removeEventListener('focusout', onLeave);
      } catch {}
    };

    setVisible(false);
  }

  function createBar(group, gIdx) {
    const bar = document.createElement('div');
    bar.className = 'bar' + (group.video ? ' on-video' : ' docked');
    bar.setAttribute('role', 'region');
    bar.setAttribute('aria-label', 'N&T media');
    bar.dataset.videoIdx = String(gIdx);

    const head = document.createElement('div');
    head.className = 'head';

    let isDragging = false, dragMoved = false, startX = 0, startY = 0, initialLeft = 0, initialTop = 0;
    head.addEventListener('pointerdown', (e) => {
      if (e.target.closest('button')) return;
      isDragging = true;
      dragMoved = false;
      startX = e.clientX;
      startY = e.clientY;
      const bRect = bar.getBoundingClientRect();
      initialLeft = bRect.left;
      initialTop = bRect.top;
      try { head.setPointerCapture(e.pointerId); } catch {}
      bar.classList.add('dragging');
    });
    head.addEventListener('pointermove', (e) => {
      if (!isDragging) return;
      const dx = e.clientX - startX;
      const dy = e.clientY - startY;
      if (Math.hypot(dx, dy) > 4) dragMoved = true;
      const winW = window.innerWidth || document.documentElement?.clientWidth || 0;
      const winH = window.innerHeight || document.documentElement?.clientHeight || 0;
      const barW = bar.offsetWidth || 312;
      const barH = bar.offsetHeight || 42;
      const curLeft = Math.max(8, Math.min(winW - barW - 8, initialLeft + dx));
      const curTop = Math.max(8, Math.min(winH - barH - 8, initialTop + dy));
      bar.style.left = curLeft + 'px';
      bar.style.top = curTop + 'px';
      bar.style.right = '';
      bar.style.bottom = '';
      bar._posSig = '';
    });
    const endDrag = (e) => {
      if (!isDragging) return;
      isDragging = false;
      bar.classList.remove('dragging');
      try { head.releasePointerCapture(e.pointerId); } catch {}
      if (dragMoved) {
        const v = group.video;
        if (v && v.isConnected) {
          try {
            const vRect = v.getBoundingClientRect();
            const bRect = bar.getBoundingClientRect();
            const offset = { dx: bRect.left - vRect.left, dy: bRect.top - vRect.top };
            bar._customOffset = offset;
            customOffsets.set(gIdx, offset);
          } catch {}
        } else {
          const bRect = bar.getBoundingClientRect();
          const offset = { fixed: true, left: bRect.left, top: bRect.top };
          bar._customOffset = offset;
          customOffsets.set(gIdx, offset);
        }
      }
    };
    head.addEventListener('pointerup', endDrag);
    head.addEventListener('pointercancel', endDrag);
    head.addEventListener('dblclick', (e) => {
      if (e.target.closest('button')) return;
      delete bar._customOffset;
      customOffsets.delete(gIdx);
      updatePositions();
    });

    const brand = document.createElement('div');
    brand.className = 'brand';

    try {
      const grip = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
      grip.setAttribute('class', 'grip');
      grip.setAttribute('viewBox', '0 0 10 16');
      grip.setAttribute('width', '8');
      grip.setAttribute('height', '12');
      grip.setAttribute('fill', 'currentColor');
      grip.innerHTML = '<circle cx="3" cy="3" r="1.2"/><circle cx="7" cy="3" r="1.2"/><circle cx="3" cy="8" r="1.2"/><circle cx="7" cy="8" r="1.2"/><circle cx="3" cy="13" r="1.2"/><circle cx="7" cy="13" r="1.2"/>';
      brand.append(grip);

      const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
      svg.setAttribute('class', 'ico');
      svg.setAttribute('viewBox', '0 0 24 24');
      svg.setAttribute('width', '13');
      svg.setAttribute('height', '13');
      svg.setAttribute('fill', 'none');
      svg.setAttribute('stroke', 'currentColor');
      svg.setAttribute('stroke-width', '2.5');
      svg.setAttribute('stroke-linecap', 'round');
      svg.setAttribute('stroke-linejoin', 'round');
      const path = document.createElementNS('http://www.w3.org/2000/svg', 'path');
      path.setAttribute('d', 'M12 3v12m0 0l-4-4m4 4l4-4M4 17v2a2 2 0 002 2h12a2 2 0 002-2v-2');
      svg.append(path);
      brand.append(svg);
    } catch {}

    const title = document.createElement('span');
    title.textContent = 'N&T';
    brand.append(title);

    const actions = document.createElement('div');
    actions.className = 'actions';

    const blockBtn = document.createElement('button');
    blockBtn.className = 'act-btn block-btn';
    blockBtn.type = 'button';
    blockBtn.title = 'Block on this site';
    blockBtn.setAttribute('aria-label', 'Block on this site');
    blockBtn.innerHTML = '<svg viewBox="0 0 24 24" width="12" height="12" fill="none" stroke="currentColor" stroke-width="2.2" stroke-linecap="round"><circle cx="12" cy="12" r="9"/><line x1="5.7" y1="5.7" x2="18.3" y2="18.3"/></svg>';
    blockBtn.addEventListener('click', (e) => {
      e.stopPropagation();
      const hostName = window.location.hostname;
      if (confirm(`Block N&T ribbon on ${hostName}?`)) {
        safeSendMessage({ action: 'blacklist-add', domain: hostName });
        disposeUi();
      }
    });

    const min = document.createElement('button');
    min.className = 'min';
    min.type = 'button';
    min.title = 'Minimize / Expand';
    min.setAttribute('aria-label', 'Minimize / Expand');
    const updateMinIcon = () => {
      const c = bar.classList.contains('collapsed');
      min.innerHTML = c
        ? '<svg viewBox="0 0 24 24" width="13" height="13" fill="none" stroke="currentColor" stroke-width="2.2" stroke-linecap="round"><line x1="12" y1="5" x2="12" y2="19"/><line x1="5" y1="12" x2="19" y2="12"/></svg>'
        : '<svg viewBox="0 0 24 24" width="13" height="13" fill="none" stroke="currentColor" stroke-width="2.2" stroke-linecap="round"><line x1="5" y1="12" x2="19" y2="12"/></svg>';
    };
    updateMinIcon();
    min.addEventListener('click', (e) => {
      e.stopPropagation();
      bar.classList.toggle('collapsed');
      updateMinIcon();
    });

    const x = document.createElement('button');
    x.className = 'x';
    x.type = 'button';
    x.innerHTML = '<svg viewBox="0 0 24 24" width="13" height="13" fill="none" stroke="currentColor" stroke-width="2.2" stroke-linecap="round"><line x1="18" y1="6" x2="6" y2="18"/><line x1="6" y1="6" x2="18" y2="18"/></svg>';
    x.title = 'Dismiss';
    x.setAttribute('aria-label', 'Dismiss');
    x.addEventListener('click', (e) => {
      e.stopPropagation();
      dismissedFor = items.map(i => i.id).join('\n');
      render();
    });

    actions.append(blockBtn, min, x);
    head.append(brand, actions);

    head.addEventListener('click', (e) => {
      if (dragMoved || e.target.closest('button')) return;
      bar.classList.toggle('collapsed');
      updateMinIcon();
    });

    const rows = document.createElement('div');
    rows.className = 'rows';
    rows.setAttribute('aria-live', 'polite');
    renderRows(rows, group);

    bar.append(head, rows);
    attachVideoListeners(bar, group);
    return bar;
  }

  function render() {
    const visible = enabled && items.length && dismissedFor !== items.map(i => i.id).join('\n');
    if (!visible) {
      disposeUi();
      return;
    }
    if (!host) {
      build();
    } else if (!host.isConnected) {
      const container = document.fullscreenElement || document.documentElement;
      container.append(host);
    }

    const groups = groupItemsByVideo(items);
    currentVideos = groups.map(g => g.video);

    if (typeof ResizeObserver !== 'undefined') {
      if (resizeObs) { try { resizeObs.disconnect(); } catch {} }
      resizeObs = new ResizeObserver(() => scheduleUpdatePositions());
      for (const v of currentVideos) {
        if (v) try { resizeObs.observe(v); } catch {}
      }
    }

    const existingBars = Array.from(root.querySelectorAll('.bar'));
    const matchedBars = new Set();
    const groupBars = [];

    // First pass: match existing bars already bound to the group's video
    for (let gIdx = 0; gIdx < groups.length; gIdx++) {
      const g = groups[gIdx];
      const match = existingBars.find(b => !matchedBars.has(b) && b._video === g.video);
      if (match) {
        matchedBars.add(match);
        groupBars[gIdx] = match;
      }
    }

    // Second pass: reuse any remaining unused existing bars
    for (let gIdx = 0; gIdx < groups.length; gIdx++) {
      if (!groupBars[gIdx]) {
        const unused = existingBars.find(b => !matchedBars.has(b));
        if (unused) {
          matchedBars.add(unused);
          groupBars[gIdx] = unused;
        }
      }
    }

    for (const b of existingBars) {
      if (!matchedBars.has(b)) {
        if (b._cleanup) { try { b._cleanup(); } catch {} b._cleanup = null; }
        b.remove();
      }
    }

    groups.forEach((group, gIdx) => {
      let bar = groupBars[gIdx];
      if (bar) {
        bar.dataset.videoIdx = String(gIdx);
        bar._posSig = '';
        if (group.video) {
          bar.classList.add('on-video');
          bar.classList.remove('docked');
        } else {
          bar.classList.add('docked');
          bar.classList.remove('on-video');
        }
        if (bar._video !== group.video) {
          attachVideoListeners(bar, group);
        }
        const rowsContainer = bar.querySelector('.rows');
        if (rowsContainer) {
          renderRows(rowsContainer, group);
        }
      } else {
        bar = createBar(group, gIdx);
        root.append(bar);
      }
    });

    updatePositions();
  }

  async function download(i, quality) {
    if (!isAlive()) { dispose(); return; }
    if (sending.has(i.id)) return;
    sending.add(i.id); states.delete(i.id);
    if (!syncRowState(i.id)) render();
    try {
      const msg = { action: 'media-download', id: i.id };
      if (quality) msg.quality = quality;
      const r = await chrome.runtime.sendMessage(msg);
      const ok = r?.ok === true && typeof r.id === 'string' && r.id.trim().length > 0;
      let errText = 'Not accepted by N&T';
      if (r?.error) {
        errText = /bridge disconnected|native messaging|could not reach|not running|host not found/i.test(r.error)
          ? 'N&T is not running'
          : r.error;
      }
      states.set(i.id, ok ? { ok: true, text: 'Accepted by N&T' } : { ok: false, text: errText });
    } catch (err) {
      if (/context invalidated/i.test(err?.message || '')) dispose();
      states.set(i.id, { ok: false, text: 'N&T unavailable (app not running)' });
    }
    sending.delete(i.id);
    if (!syncRowState(i.id)) render();
  }

  function sameItemList(a, b) {
    if (a === b) return true;
    if (!Array.isArray(a) || !Array.isArray(b)) return false;
    if (a.length !== b.length) return false;
    for (let i = 0; i < a.length; i++) {
      const x = a[i], y = b[i];
      if (x.id !== y.id || x.size !== y.size || x.quality !== y.quality || x.complete !== y.complete || x.title !== y.title) {
        return false;
      }
    }
    return true;
  }

  function setItems(next) {
    const list = Array.isArray(next) ? next : [];
    if (sameItemList(items, list)) return;
    items = list;
    if (!items.length) {
      dismissedFor = '';
      assignedVideoMap.clear();
    } else {
      const currentIds = new Set(items.map(i => i.id));
      for (const id of assignedVideoMap.keys()) {
        if (!currentIds.has(id)) assignedVideoMap.delete(id);
      }
      for (const id of selectedQualities.keys()) {
        if (!currentIds.has(id)) selectedQualities.delete(id);
      }
    }
    render();
  }

  const MEDIA_TAG_RE = /^(?:VIDEO|AUDIO|SOURCE|TRACK)$/;
  function nodeMayCarryMedia(node) {
    if (!node || node.nodeType !== 1) return false;
    if (node === host || node.id === 'nt-media-ribbon' || node.id === 'neodm-ribbon') return false;
    if (MEDIA_TAG_RE.test(node.nodeName)) return true;
    return node.childElementCount > 0 && Boolean(node.querySelector('video,audio,source,track'));
  }

  const schedule = (mutations) => {
    if (!isAlive()) { dispose(); return; }
    if (Array.isArray(mutations) && mutations.length > 0) {
      let relevant = false;
      for (let i = 0; i < mutations.length; i++) {
        const m = mutations[i];
        if (m.type === 'attributes') {
          if (m.target && MEDIA_TAG_RE.test(m.target.nodeName)) { relevant = true; break; }
        } else if (m.type === 'childList') {
          const added = m.addedNodes;
          for (let j = 0; j < added.length; j++) {
            if (nodeMayCarryMedia(added[j])) { relevant = true; break; }
          }
          if (relevant) break;
        }
      }
      if (!relevant) return;
    }
    if (timer === null) timer = setTimeout(scanDom, SCAN_MS);
  };

  function dispose() {
    try { obs?.disconnect(); } catch {}
    if (timer !== null) { clearTimeout(timer); timer = null; }
    for (const e of events) {
      try { document.removeEventListener(e, schedule, { capture: true, passive: true }); } catch {}
    }
    try { window.removeEventListener('scroll', scheduleUpdatePositions, { capture: true }); } catch {}
    try { window.removeEventListener('resize', scheduleUpdatePositions); } catch {}
    try { document.removeEventListener('fullscreenchange', onFullscreenChange); } catch {}
    try { document.removeEventListener('webkitfullscreenchange', onFullscreenChange); } catch {}
    disposeUi();
    delete globalThis.__neodmRibbon;
    delete globalThis.__ntRibbon;
  }

  function safeSendMessage(message) {
    if (!isAlive()) { dispose(); return Promise.resolve(); }
    try {
      const p = chrome.runtime.sendMessage(message);
      if (p && typeof p.catch === 'function') {
        return p.catch(err => {
          if (/context invalidated/i.test(err?.message || '')) dispose();
        });
      }
      return Promise.resolve(p);
    } catch (err) {
      if (/context invalidated/i.test(err?.message || '')) dispose();
      return Promise.resolve();
    }
  }

  // Direct <video>/<audio> sources (blob: and encrypted media are ignored; the network sniffer covers streamed media).
  function scanDom() {
    if (!isAlive()) { dispose(); return; }
    timer = null;
    const videos = getAllVideos();
    if (!videos.length) {
      if (lastDom !== '[]') { lastDom = '[]'; }
      return;
    }
    const sources = [];
    const isYt = /(^|\.)youtube\.com$/i.test(window.location.hostname) || /(^|\.)youtu\.be$/i.test(window.location.hostname);
    const pageUrl = window.location.href;
    const docTitle = isYt ? (resolveTitle(null) || (document.title ? document.title.trim() : '')) : '';

    for (let vi = 0; vi < videos.length; vi++) {
      const m = videos[vi];
      if (m.mediaKeys) continue;
      let url = '';
      if (m.currentSrc && /^https?:/i.test(m.currentSrc)) url = m.currentSrc;
      else if (m.getAttribute('src') && /^https?:/i.test(m.src)) url = m.src;
      else {
        const srcEls = m.querySelectorAll('source[src]');
        for (let si = 0; si < srcEls.length; si++) {
          if (/^https?:/i.test(srcEls[si].src)) { url = srcEls[si].src; break; }
        }
      }

      const duration = (Number.isFinite(m.duration) && m.duration > 0) ? Math.round(m.duration) : 0;
      const height = m.videoHeight || 0;
      const width = m.videoWidth || 0;
      const entry = { url: url || (isYt && pageUrl ? pageUrl : 'blob:'), tag: m.tagName.toLowerCase() };
      if (isYt && pageUrl) entry.pageUrl = pageUrl;
      if (duration > 0) entry.duration = duration;
      if (height > 0) entry.height = height;
      if (width > 0) entry.width = width;
      if (isYt && docTitle) entry.title = docTitle;

      if (url || isYt) {
        if (isYt && entry.url === pageUrl && sources.some(s => s.url === pageUrl)) {
          continue;
        }
        sources.push(entry);
      } else if (/^blob:/i.test(m.currentSrc || '')) {
        sources.push(entry);
      }

      try {
        const tracks = m.querySelectorAll('track[src]');
        for (let ti = 0; ti < tracks.length; ti++) {
          const tr = tracks[ti];
          const tSrc = tr.src || tr.getAttribute('src');
          if (tSrc && /^https?:/i.test(tSrc)) {
            sources.push({ url: tSrc, tag: 'track', title: tr.label || '' });
          }
        }
      } catch {}
    }
    const sig = JSON.stringify(sources);
    if (sig === lastDom) return; lastDom = sig;
    if (sources.length) safeSendMessage({ action: 'media-dom', sources });
  }

  function cleanGrabUrl(raw) {
    if (!raw || typeof raw !== 'string') return null;
    const trimmed = raw.trim();
    if (!trimmed || trimmed.startsWith('#')) return null;
    if (/^(?:javascript|mailto|data|blob):/i.test(trimmed)) return null;
    try {
      const base = document.baseURI || window.location.href;
      const u = new URL(trimmed, base);
      if (u.protocol !== 'http:' && u.protocol !== 'https:') return null;
      if (!/^https?:\/\/(?:www\.)?mega\.nz\/(?:file|folder|#!)/i.test(u.href)) u.hash = '';
      return u.href;
    } catch {
      return null;
    }
  }

  function extractPageLinks() {
    const urls = new Set();
    const anchors = document.querySelectorAll('a[href]');
    for (let i = 0; i < anchors.length; i++) {
      const a = anchors[i];
      const raw = a.getAttribute('href') || a.href;
      const cleaned = cleanGrabUrl(raw);
      if (cleaned) urls.add(cleaned);
      else if (typeof raw === 'string' && /^magnet:\?xt=urn:bt(?:ih|mh):[a-z0-9]{20,}/i.test(raw.trim())) {
        urls.add(raw.trim());
      }
    }
    return Array.from(urls);
  }

  const MEDIA_REGEX = /\.(?:mp4|mkv|webm|avi|mov|wmv|flv|m4v|mp3|m4a|aac|flac|wav|ogg|opus|jpg|jpeg|png|webp|gif|svg|ts|m3u8)(?:[?#]|$)/i;

  function extractPageMedia() {
    const urls = new Set();
    for (const item of items) {
      const u1 = cleanGrabUrl(item.url);
      if (u1) urls.add(u1);
      const u2 = cleanGrabUrl(item.rawUrl);
      if (u2) urls.add(u2);
    }
    const videos = document.querySelectorAll('video, video source');
    for (let i = 0; i < videos.length; i++) {
      const v = videos[i];
      const u = cleanGrabUrl(v.currentSrc || v.src || v.getAttribute('src'));
      if (u) urls.add(u);
    }
    const audios = document.querySelectorAll('audio, audio source');
    for (let i = 0; i < audios.length; i++) {
      const a = audios[i];
      const u = cleanGrabUrl(a.currentSrc || a.src || a.getAttribute('src'));
      if (u) urls.add(u);
    }
    const imgs = document.querySelectorAll('img, picture source');
    for (let i = 0; i < imgs.length; i++) {
      const img = imgs[i];
      const u = cleanGrabUrl(img.currentSrc || img.src || img.getAttribute('src'));
      if (u) urls.add(u);
      const srcset = img.getAttribute('srcset');
      if (srcset) {
        for (const candidate of srcset.split(',')) {
          const part = candidate.trim().split(/\s+/)[0];
          const cu = cleanGrabUrl(part);
          if (cu) urls.add(cu);
        }
      }
    }
    const anchors = document.querySelectorAll('a[href]');
    for (let i = 0; i < anchors.length; i++) {
      const a = anchors[i];
      const raw = a.getAttribute('href') || a.href;
      if (MEDIA_REGEX.test(raw)) {
        const u = cleanGrabUrl(raw);
        if (u) urls.add(u);
      }
    }
    return Array.from(urls);
  }

  try {
    if (isAlive()) {
      obs = new MutationObserver(schedule);
      obs.observe(document.documentElement, { subtree: true, childList: true, attributes: true, attributeFilter: ['src'] });
      for (const e of events) document.addEventListener(e, schedule, { capture: true, passive: true });
      document.addEventListener('playing', schedule, { capture: true, passive: true });
      for (const ytEvent of ['yt-navigate-finish', 'yt-player-updated', 'spfdone']) {
        try { window.addEventListener(ytEvent, schedule, { passive: true }); } catch {}
      }
      window.addEventListener('scroll', scheduleUpdatePositions, { passive: true, capture: true });
      window.addEventListener('resize', scheduleUpdatePositions, { passive: true });
      document.addEventListener('fullscreenchange', onFullscreenChange, { passive: true });
      document.addEventListener('webkitfullscreenchange', onFullscreenChange, { passive: true });
      window.addEventListener('click', (e) => {
        if (!e.isTrusted) return;
        const link = e.target && e.target.closest ? e.target.closest('a[href]') : null;
        if (!link || !link.href) return;
        if (e.altKey && !e.shiftKey && !e.ctrlKey) {
          e.preventDefault();
          e.stopPropagation();
          safeSendMessage({ action: 'force-download', url: link.href, referer: window.location.href });
        } else if (e.shiftKey && !e.altKey) {
          safeSendMessage({ action: 'bypass-download', url: link.href });
        }
      }, { capture: true, passive: false });

      chrome.runtime.onMessage.addListener((m, sender, sendResponse) => {
        if (!isAlive()) { dispose(); return; }
        if (m && (m.type === 'nt-media' || m.type === 'neodm-media')) setItems(m.items);
        if (m && m.action === 'grab-links') {
          sendResponse({ links: extractPageLinks(), pageUrl: window.location.href });
          return true;
        }
        if (m && m.action === 'grab-media') {
          sendResponse({ links: extractPageMedia(), pageUrl: window.location.href });
          return true;
        }
      });
      chrome.storage.onChanged.addListener((c, area) => {
        if (!isAlive()) { dispose(); return; }
        if (area === 'local' && c.ribbonEnabled) { enabled = c.ribbonEnabled.newValue !== false; render(); }
      });
      chrome.storage.local.get('ribbonEnabled').then(s => {
        if (!isAlive()) { dispose(); return; }
        enabled = s.ribbonEnabled !== false;
        return safeSendMessage({ action: 'media-list' });
      }).then(r => {
        if (r?.items) setItems(r.items);
      }).catch(() => {});
    }
  } catch {
    dispose();
  }
  if (isAlive()) scanDom();
  globalThis.__ntGrabber = { cleanGrabUrl, extractPageLinks, extractPageMedia, MEDIA_REGEX };
  globalThis.__ntRibbon = globalThis.__neodmRibbon = { refresh: scanDom, items: () => items.slice(), dispose };
})();
