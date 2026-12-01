# N&T (NeoDM) Browser Integration (Chrome / Edge / Brave / Firefox)

Original MV3 extension plus a native messaging host (`com.ndm.bridge` and `com.nt.bridge`). MIT licensed with this project.

Extension ID: `kjfdpkddfacldnpgpikhllihdnoieobg` (single source of truth: `tools/extension-id.txt`). Firefox Gecko ID: `neodm@unlimitedera.com`.

## Signing key and ID

- One RSA-2048 key pair. The public key is in `extension/manifest.json` (`key`), so the ID is the same for unpacked loads and for the CRX. The private key is `keys/neodm-extension.pem`.
- The `.pem` is git-ignored, never inside `extension/`, the CRX or any installer payload. Back it up in a password manager or an offline copy. If it is lost, a new key means a new extension ID: every install of the native host must then be re-registered with the new ID.
- `node tools/pack-extension.cjs --init-key` creates the key only if missing (it never overwrites) and writes the manifest key and `tools/extension-id.txt`.
- `node tools/pack-extension.cjs` builds `dist/NeoDM.crx` (CRX3, `sha256_with_rsa`, deterministic, no browser needed) plus `dist/firefox/` and `dist/N&T-Firefox.zip`. It refuses to run if pem-ID, manifest-ID and `tools/extension-id.txt` disagree, or if `extension/` contains anything except runtime files (manifest, background/bridge/sniff/content/popup scripts, popup.html/css, icons).
- `scripts/install.ps1` derives the ID from the manifest key, checks it against `tools/extension-id.txt`, and writes it into `bridge-config.json` and the native host manifests (`com.ndm.bridge` and `com.nt.bridge`). It registers the host under HKCU for Chrome, Edge, Brave, and Mozilla Firefox.

## Installing the extension

Chrome, Edge and Brave block installing a CRX from outside their store. Drag and drop shows "package is invalid" or the extension is disabled, unless Developer mode is used or an enterprise policy (`ExtensionInstallForcelist` / `ExtensionInstallAllowlist` with a hosted update manifest) is configured. So:

1. Build/publish host and app to `dist/host`, `dist/app`; run `powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\install.ps1`.
2. Open `chrome://extensions` (or `edge://extensions`), enable Developer mode, Load unpacked, select `extension/`. The ID shown must equal `kjfdpkddfacldnpgpikhllihdnoieobg`.
3. `dist/NeoDM.crx` is the signed distributable (for a policy-based deployment or archiving); it is not a one-click install.

Disable other download-manager extensions to avoid duplicate captures.

## Media ribbon

`background.js` listens to `chrome.webRequest.onHeadersReceived` (response headers only, skipped on incognito tabs) and keeps a per-tab list in `chrome.storage.session` (survives MV3 worker restarts; cleared when the tab navigates, including single-page navigation, or closes). The content script (top frame) shows a ribbon in a closed shadow root: type, quality when known, size, Download with N&T, dismiss (`×`). The toolbar badge shows the number of detected items. Popup toggle "Show media ribbon" turns it off.

What counts as media:

- `Content-Type` `video/*` or `audio/*`, status 200/206, total size >= 512 KB (Content-Length, or the total in Content-Range).
- Direct HLS (`.m3u8`) and DASH (`.mpd`) playlists as stream items, while ignoring raw media segments (`.ts`, `.m4s`) and encrypted/DRM manifests.
- `googlevideo.com/videoplayback`: per-chunk `range`/`rn`/`rbuf` are stripped so all chunks of a stream are one entry, and `clen` is the size. Audio-only (e.g. itag 140/251) and video-only (e.g. itag 137/248) streams are labelled clearly alongside combined formats.
- Direct `<video>`/`<audio>` `src`/`<source>` URLs (http/https). `blob:` and encrypted (`mediaKeys`) sources are skipped.

The ribbon sends only an item id; the worker looks up its own sniffed URL, so a page cannot make the extension download arbitrary URLs. Request sent over the native contract: `{url, fileName, referer, method:"GET", cookie}`; `fileName` is the sanitized page title + extension (+ quality / track info), empty for DOM sources that already have a file name; `referer` is the tab URL.

Capabilities and limits: `NT.Core` handles high-quality YouTube downloads via `yt-dlp` and `.m3u8` HLS streams via parallel chunking + `ffmpeg` MP4 remuxing when those external binaries are available (see `src/NT.Core/README.md`). DRM (Widevine/EME) content cannot be downloaded. Only the top frame shows the ribbon; media loaded by iframes is still sniffed per tab.

## Capture, timeouts and cancel

Browser-download capture is on by default (popup; explicit off is respected). When a download is captured the extension cancels and erases the browser download immediately (`downloads.onCreated`, then `cancel`, `removeFile` when a file already exists, and `erase` for the history entry). The desktop app shows an options dialog in front of the browser while the native host streams `{"pending":true}` heartbeat frames every 15 s (`keepAlive:true`) so there is no fixed timeout while the user is deciding; if the host stops answering for 60 s or fails, the extension restarts the browser download (`downloads.download`). Legacy hosts without `keepAlive` keep the 330 s timeout. A durable `{ok:true,id}` ACK means N&T owns the download; `{ok:false,cancelled:true}` discards intentionally. Only verified HTTP(S) GET downloads outside incognito tabs are captured; blob, data, FTP, POST, and extension-initiated downloads are skipped. Bulk link capture (`all-links` / `all-media`) chunks URLs within the 64 KiB native-frame budget, checks opt-in cookie permissions, and isolates per-site cookies in `BulkImportWindow`.

Cookies: separate opt-in plus the optional `cookies` permission; never logged.

## Native contract

Host names: `com.ndm.bridge` and `com.nt.bridge`; stdio frames: 4-byte little-endian UTF-8 length + JSON; max 65,536 bytes. Caller argument must match `chrome-extension://<ID>/` for Chromium or the installed Firefox host manifest path + `neodm@unlimitedera.com` for Firefox. `{"action":"ping"}` returns `{"ok":true,"host":"com.ndm.bridge","keepAlive":true}` and has no effect on the queue. Pipe `NT.Downloads` (current user only): request `{"url","fileName","referer","cookie"}`, reply JSON line `{"ok":true,"id":"..."}` or `{"ok":false,"error":"..."}`; batch actions `import-batch` and `batch-chunk` also await the desktop pipe reply.

## Tests and tools

- `npm ci --prefix tests --ignore-scripts --no-fund --no-audit`, then `node --test tests/extension-tests.cjs tests/extension-advanced-tests.cjs tests/extension-v130-tests.cjs tests/extension-v132-tests.cjs tests/extension-v133-tests.cjs tests/extension-v142-tests.cjs tests/extension-firefox-tests.cjs tests/extension-batch-tests.cjs`.
- Real-browser smoke (Edge/Chrome/Brave if installed, isolated temp profile): `node tests/extension-browser-smoke.cjs`.
- `node tools/make-icons.cjs` regenerates the icons; `dotnet run --project src/NT.NativeHost/NT.NativeHost.csproj -- --self-test` tests native framing and pipe control.
- `scripts/uninstall.ps1` removes HKCU registrations for Chrome, Edge, Brave, and Firefox.

## Firefox support

Firefox WebExtension support is provided with a dedicated manifest in `extension-firefox/manifest.json` using the Gecko extension ID `neodm@unlimitedera.com` (`strict_min_version: 115.0` for `chrome.storage.session`).
The native messaging bridge registers `com.ndm.bridge` and `com.nt.bridge` under `Mozilla\NativeMessagingHosts` with `allowed_extensions` configuration.
Firefox builds output to `dist/firefox/` and `dist/N&T-Firefox.zip` (and install to `extension\firefox\` in the MSI) for loading via `about:debugging#/runtime/this-firefox`.
