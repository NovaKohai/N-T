/* Original NDM bridge; no third-party browser integration code. */
(function (scope) {
  const http = value => { try { const u = new URL(value); return ['http:', 'https:'].includes(u.protocol) && !u.username && !u.password; } catch { return false; } };
  const ack = reply => reply?.ok === true && typeof reply.id === 'string' && reply.id.trim().length > 0;
  const quiet = async fn => { try { return await fn(); } catch { return undefined; } };
  /** Last path component of what the browser chose (Windows or POSIX path), safe for the host's strict file-name check; '' when unusable. */
  function baseName(value) {
    let n = String(value || '').split(/[\\/]/).pop().replace(/[\u0000-\u001f\u007f<>:"|?*]/g, '_').replace(/\.(crdownload|part|download)$/i, '').trim();
    if (n === '.' || n === '..') return '';
    return Array.from(n).slice(0, 255).join('');
  }
  /** Content type of the download if it is a plain type/subtype of at most 100 characters; '' otherwise. */
  function mimeOf(value) {
    const t = String(value || '').split(';')[0].trim();
    return t.length <= 100 && /^[A-Za-z0-9][A-Za-z0-9!#$&^_.+-]*\/[A-Za-z0-9][A-Za-z0-9!#$&^_.+-]*$/.test(t) ? t : '';
  }
  /** Extracts a safe file name from a Content-Disposition header (RFC 5987 filename* beats plain filename). */
  function extractCdFilename(header) {
    if (!header || typeof header !== 'string') return '';
    const semi = header.indexOf(';');
    if (semi < 0) return '';
    let plain = '', extended = '';
    const rest = header.slice(semi + 1);
    const rx = /(?:^|;)\s*(filename\*|filename)\s*=\s*(?:"((?:\\.|[^"])*)"|([^;]*))/gi;
    let m;
    while ((m = rx.exec(rest)) !== null) {
      const key = m[1].toLowerCase();
      let val = (m[2] !== undefined ? m[2].replace(/\\(["\\])/g, '$1') : (m[3] || '')).trim();
      if (!val) continue;
      if (key === 'filename*' && !extended) {
        const q1 = val.indexOf("'"), q2 = q1 >= 0 ? val.indexOf("'", q1 + 1) : -1;
        if (q2 >= 0) val = val.slice(q2 + 1);
        try { extended = decodeURIComponent(val); } catch { extended = val; }
      } else if (key === 'filename' && !plain) {
        try { plain = /%[0-9A-Fa-f]{2}/.test(val) ? decodeURIComponent(val) : val; } catch { plain = val; }
      }
    }
    return baseName(extended || plain);
  }
  /** Stops the browser's own download and leaves nothing behind: no partial file, no finished file, no history entry. */
  async function discard(item, api) {
    await quiet(() => api.cancel(item.id));
    const current = (await quiet(() => api.search({ id: item.id })))?.[0];
    if (current && current.state === 'complete' && current.exists !== false) await quiet(() => api.removeFile(item.id));
    await quiet(() => api.erase({ id: item.id }));
    return current;
  }
  /**
   * Hands a browser download over to NeoDM. The browser download is cancelled and erased FIRST (before NeoDM shows its dialog),
   * so it can never run next to the NeoDM transfer. Outcomes:
   *   ack            -> { ok: true, id }                     NeoDM owns the download
   *   user cancelled -> { ok: false, cancelled: true }       discarded, by the user's choice
   *   hard failure   -> { ok: false, restarted: true, ... }  app unreachable / error: the download is restarted in the browser
   */
  async function transfer(item, api, send, knownGet, hint) {
    if (!knownGet || !http(item.url) || !http(item.finalUrl || item.url) || item.state !== 'in_progress' || item.paused || item.byExtensionId || item.incognito) return { skipped: true };
    const hintedUrl = (hint?.finalUrl && http(hint.finalUrl)) ? hint.finalUrl : '';
    const url = (item.finalUrl && item.finalUrl !== item.url ? item.finalUrl : '') || hintedUrl || item.finalUrl || item.url;
    const current = await discard(item, api);
    // (a) The name the browser itself decided (item, onDeterminingFilename/webRequest hint, or the record seen while cancelling) and its content type; the app resolves the rest.
    const fileName = baseName(item.filename || hint?.filename || current?.filename), mime = mimeOf(item.mime || hint?.mime || current?.mime);
    let failure;
    try {
      const reply = await send({ url, fileName, referer: http(item.referrer) ? item.referrer : '', method: 'GET', ...(mime ? { mime } : {}) });
      if (ack(reply)) return reply;
      failure = new Error('No durable acceptance acknowledgement');
    } catch (e) {
      if (e?.cancelled === true) return { ok: false, cancelled: true, error: 'Discarded: you cancelled the download in N&T.' };
      failure = e;
    }
    try { await api.download({ url, conflictAction: 'uniquify' }); }
    catch { return { ok: false, error: 'N&T could not take the download and the browser could not restart it: ' + url }; }
    return { ok: false, restarted: true, error: 'N&T was unavailable (' + (failure?.message || 'error') + '); the download was restarted in the browser.' };
  }
  scope.NDMBridge = { http, ack, transfer, discard, baseName, mimeOf, extractCdFilename };
  if (typeof module !== 'undefined') module.exports = scope.NDMBridge;
})(globalThis);
