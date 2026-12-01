# Product

<!-- impeccable:product-schema 1 -->

## Platform

web

## Users

- **Primary users:** Everyday Windows 10 and Windows 11 desktop users downloading files, streaming media, YouTube/audio tracks, or torrents via Chrome, Edge, or Brave who want fast, reliable transfers without ads, subscriptions, or technical jargon in the main workspace.
- **Secondary users:** Power users and developers who occasionally tune per-download schedules, KB/s speed caps, connection concurrency, SHA-256 checksums, proxies, batch page link grabbing, or per-domain extension rules—kept accessible under `Options`, `More options`, and collapsible extension accordions rather than crowding defaults.

## Product Purpose

Provide a free, standalone Windows download manager and companion browser extension that accelerates HTTP(S) downloads, captures streaming media and links directly from the browser, and manages BitTorrent/magnet downloads cleanly inside one reliable local queue—eliminating browser transfer fragility and third-party adware.

## Positioning

- **Open, zero-bloat utility:** Free and MIT-licensed with no user accounts, cloud relays, tracking telemetry, nagware, or paid tiers.
- **Unified Windows queue:** Combines multi-connection HTTP(S) acceleration (up to 32 validated byte-range segments), YouTube/HLS media capture, and BitTorrent/magnet support alongside an interactive Chromium MV3 browser integration.
- **Safety and recovery by design:** Atomic checkpointed queue persistence (`queue.json` + lock), validator-checked range resumption, adaptive HTTP 429/503 host backoff, non-destructive collision handling, and path-traversal protection for torrents.

## Operating Context

- **Surfaces in repository:**
  - **Windows Desktop App (`src/NT.App`):** .NET 8 WPF native desktop client (`.exe` built to `dist/app/NT.exe`).
  - **Browser Extension & Video Bar (`extension/`):** Chromium MV3 extension (`popup.html`, `content.js` shadow-DOM floating media ribbon, `background.js`) communicating locally with the app over Windows Named Pipes via `src/NT.NativeHost`.
  - **Web Landing & Update Portal (`public/`, `worker/`):** Static consumer download landing page (`public/index.html`) paired with a Cloudflare Worker (`worker/index.js`) serving update metadata and MSI installers.
- **Local browser-to-app bridge:** The extension talks directly to the local native host on Windows (`com.ndm.bridge` / `com.nt.bridge` over named pipe `NT.Downloads`); downloads and credentials stay on the user's machine.
- **Environment dependencies:** Optional external tools (`yt-dlp.exe` and `ffmpeg`) power YouTube/HLS merging and audio conversion, with clear inline fallback prompts when absent.

## Capabilities and Constraints

- **Primary experience:** Default UI labels, menus, status lines, extension toggles, and landing-page copy prioritize plain everyday language; technical parameters live behind explicit progressive disclosure (`Options…`, `More options`, collapsible details).
- **Identity & compatibility contract:** Present **N&T** as the user-facing product name while strictly preserving legacy `NeoDM` / `ndm` internal compatibility identifiers (`com.ndm.bridge`, `NeoDM.crx`, `NeoDM-Setup*.msi`, registry keys, `.ndm-staging`, `NDM_STATE_DIR`).
- **Forbidden-name build gate:** Automated scans in `build.ps1` reject prohibited competitor/legacy product names across all code, markup, copy, docs, scripts, tests, and first-party binaries.
- **Extension runtime file lock:** `extension/` must contain only the exact verified runtime file set asserted by `tests/extension-tests.cjs` and packed into `dist/NeoDM.crx`.
- **Installer & update integrity:** Per-machine WiX 5 MSI (`artifacts/N&T-Setup.msi`) keeps fixed `UpgradeCode`, launches non-elevated via Explorer, and signs/verifies updates against published `SHA256SUMS.txt`.
- **Verification gate:** `build.ps1` is the single truth gate (13 C# suites, native-host self-test, 8 Node suites, publish, CRX signing, forbidden-name scan).

## Brand Commitments

- **User-facing name:** `N&T` (repository and legacy compatibility identity: `NeoDM`).
- **Creator & license:** Open-source MIT project created by `unlimitedera` (`github.com/NovaKohai/N-T`).
- **Voice & clarity:** Calm, direct, trustworthy utility software—concise labels, no alarmist browser warnings, no developer CLI setup exposed to everyday landing-page visitors, and English/Arabic RTL support inside `What's new`.
- **Visual design contract:** Existing theme/control rules live in `docs/DESIGN.md` and `src/NT.App/Themes/` (keep untouched during `init`).

## Evidence on Hand

- `README.md`, `CHANGELOG.md`, `Directory.Build.props` (current version `1.4.6`)
- `docs/DESIGN.md`, `docs/CHROME.md`, `docs/TORRENT.md`, `docs/UPDATES.md`, `docs/CLOUDFLARE_UPDATES.md`, `docs/VERSIONING.md`
- `public/index.html`, `public/preview.png`, `public/updates/version.json`, `public/updates/SHA256SUMS.txt`
- `docs/images/logo.png` and rendered theme screenshots in `docs/images/themes/`
- Built outputs: `dist/app/NT.exe`, `dist/host/NT.NativeHost.exe`, `dist/NeoDM.crx`, `artifacts/N&T-Setup.msi`
- **No fabricated claims:** There are no customer testimonials, enterprise logos, third-party speed-comparison benchmarks, or commercial pricing tiers; future surfaces must never invent them.

## Product Principles

1. **Clarity before control:** Keep main flows immediate and readable for normal users while preserving full power depth inside progressive disclosures (`Options`, `More options`).
2. **Safe recovery over silent corruption:** Never append unvalidated chunks or write outside target folders; fail closed on corruption and explain errors plainly.
3. **Local privacy by default:** Keep browser-to-app handshakes, queues, and optional sign-in cookies strictly on-device with zero external tracking.
4. **Consistency across surfaces:** Match terminology, status semantics, and visual restraint across the Windows app, browser popup, floating video bar, and download website.

## Accessibility & Inclusion

- Maintain minimum `>= 4.5:1` contrast for normal text and `>= 3:1` for disabled/large states across all 9 desktop themes (`Light`, `Dark`, `System`, `Midnight`, `Graphite`, `Ocean`, `Forest`, `Rose`, `Paper`) and custom accents, enforced by `NT.App.ThemeTests`.
- Support Windows DPI scaling cleanly (`100%`, `125%`, `150%` verified by `NT.App.ReleaseTests`), keyboard access keys (`_`), automation properties, and readable `>= 12px` web/extension typography.
- Support both LTR English and RTL Arabic release notes in `AboutWindow` / `UpdateWindow`.
