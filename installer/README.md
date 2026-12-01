# N&T (NeoDM) Installer

Per-machine Windows Installer package (`artifacts\N&T-Setup.msi`, WiX 5). It asks for elevation once (UAC) and installs to `C:\Program Files\N&T`.

## Build
```
dotnet tool install --global wix --version 5.0.2
wix extension add -g WixToolset.UI.wixext/5.0.2
wix extension add -g WixToolset.Util.wixext/5.0.2
powershell -File build-installer.ps1        # needs dist\app, dist\host, dist\NeoDM.crx, dist\firefox (run build.ps1 first)
```
`build-installer.ps1 -AppExe <name>` builds with a different app executable name (the default is `NT.exe`). The script prints the SHA-256.

## What it installs
- App, `host\NT.NativeHost.exe` + `bridge-config.json` + Chrome/Edge/Brave and Firefox host manifests (`com.ndm.bridge*.json`, `com.nt.bridge*.json`) with allowed origin `chrome-extension://kjfdpkddfacldnpgpikhllihdnoieobg/` and Firefox extension ID `neodm@unlimitedera.com`
- `extension\NeoDM.crx`, `extension\unpacked\` (Chromium), `extension\firefox\` (Firefox), `LICENSE.txt` (MIT)
- Start Menu: N&T, "Install N&T browser extension"; optional desktop shortcut; an Apps & Features entry
- Registers N&T for `magnet:` links and `.torrent` files (HKLM Capabilities / Open with; the default can still be changed in Windows; uninstall removes it)
- HKLM `Run\N&T` (startup), HKLM `NativeMessagingHosts\com.ndm.bridge` & `com.nt.bridge` for Chrome, Edge, Brave, and Mozilla Firefox

## Silent install
`msiexec /i N&T-Setup.msi /qn [INSTALLFOLDER="D:\N&T"] [RUN_AT_STARTUP=0] [DESKTOP_SHORTCUT=1] [INSTALL_POLICY=1] [NO_LAUNCH=1]`

## Upgrade, running app, launch
- Upgrade: a newer MSI with the same UpgradeCode upgrades in place (`MajorUpgrade`). An older one is refused ("A newer version of N&T is already installed..."). The installer never touches settings and download state in `%LOCALAPPDATA%\N&T`. Every install or upgrade rewrites the host manifests, bridge config, update.xml, startup entry and extension files (skipping uninstall cleanup when upgrading in-place).
- Running app: before it touches any files, a pre-install action closes N&T (`NT.exe`, `NT.NativeHost.exe` and legacy process names) with no prompt.
- Launch: after an install or upgrade (not after uninstall), setup starts N&T once through the user's Explorer shell, so it runs non-elevated in the interactive session. `NO_LAUNCH=1` skips this. Setup also skips it when msiexec runs as SYSTEM, because there is no interactive user.
- Artwork: the icon comes from `src\NT.App\Assets\NT.ico` (Apps & Features, shortcuts). `build-installer.ps1` generates the wizard banner and welcome bitmaps from it.

## Browser extension
Chrome, Edge and Brave refuse to auto-install a non-store extension on a PC that is not domain or MDM managed (`chrome://policy` shows the forcelist entry as `[BLOCKED]`). So the installer does not write a policy by default. The finish page checkbox and the Start Menu shortcut "Install N&T browser extension" open the extension folder and each installed browser's extensions page (supporting both Chromium `extension\unpacked` and Firefox `extension\firefox`).

`INSTALL_POLICY=1` (off by default) also writes `ExtensionInstallForcelist` value `7421` for each detected Chromium browser. It only takes effect on managed machines, and those browsers then show "Managed by your organization". Uninstall removes only that value and any policy keys it leaves empty, never other policies.

## Installer extension page
The wizard has a "Browser extension" page with an unchecked box "Also install through browser policy". Checking it sets `INSTALL_POLICY=1` (the CRX policy route, effective only on managed PCs). Both the Chromium unpacked folder, Firefox folder, and NeoDM.crx are always installed.

## Updates
N&T can update itself from GitHub releases or Cloudflare Workers by running this MSI (`msiexec /i <msi> /passive`, elevated). `build-installer.ps1` also writes `artifacts\N&T-Setup-<version>.msi`, legacy alias copies, and `artifacts\SHA256SUMS.txt` (see `docs/UPDATES.md`). The updater verifies SHA-256 checksums strictly before starting installation; automatic update checks can be toggled in Options > General.
