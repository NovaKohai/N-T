[CmdletBinding()]
param([string]$AppExe = 'NT.exe', [string]$PolicyDefault = "0")
# Builds artifacts\N&T-Setup.msi from dist\ (run build.ps1 first). Requires: dotnet tool install --global wix --version 5.0.2
# and: wix extension add -g WixToolset.UI.wixext/5.0.2 ; wix extension add -g WixToolset.Util.wixext/5.0.2
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$inst = Join-Path $root 'installer'
$AppDir = Join-Path $root 'dist\app'; $HostDir = Join-Path $root 'dist\host'; $ExtDir = Join-Path $root 'extension'; $FfExtDir = Join-Path $root 'dist\firefox'
$Crx = Join-Path $root 'dist\NeoDM.crx'
foreach ($p in @("$AppDir\$AppExe", "$HostDir\NT.NativeHost.exe", $Crx, "$ExtDir\manifest.json", "$FfExtDir\manifest.json")) { if (-not (Test-Path -LiteralPath $p)) { throw "Missing input: $p" } }
$extId = (Get-Content -LiteralPath (Join-Path $root 'tools\extension-id.txt') -Raw).Trim()
# Single source of truth: Directory.Build.props (docs/VERSIONING.md). The extension manifest and the built app must agree (build.ps1 syncs them).
$version = [regex]::Match((Get-Content -LiteralPath (Join-Path $root 'Directory.Build.props') -Raw), '<Version>\s*(\d+\.\d+\.\d+)\s*</Version>').Groups[1].Value
if (-not $version) { throw 'Directory.Build.props has no <Version>' }
$manifestVersion = (Get-Content -LiteralPath "$ExtDir\manifest.json" -Raw | ConvertFrom-Json).version
if ($manifestVersion -ne $version) { throw "Extension manifest version $manifestVersion != product version $version; run build.ps1" }
$appInfo = (Get-Item -LiteralPath "$AppDir\$AppExe").VersionInfo.ProductVersion
if ($appInfo -notlike "$version*") { throw "dist\app is version $appInfo, expected $version; run build.ps1" }
$payload = Join-Path $inst 'payload'; New-Item -ItemType Directory -Force $payload | Out-Null
# Placeholders for generated files (rewritten at install time by configure.ps1 so the MSI owns/removes them).
New-Item -ItemType Directory -Force "$payload\x\host", "$payload\x\extension" | Out-Null
& (Join-Path $inst 'configure.ps1') -Dir "$payload\x" -AppExe $AppExe -ExtId $extId -Version $version
Move-Item -Force "$payload\x\host\*.json" $payload; Move-Item -Force "$payload\x\extension\update.xml" $payload
Remove-Item -Recurse -Force "$payload\x"
# MIT license as RTF for the license dialog.
$lic = Get-Content -LiteralPath (Join-Path $root 'LICENSE') -Raw
$rtf = '{\rtf1\ansi\deff0{\fonts{\f0 Segoe UI;}}\f0\fs20 ' + (($lic -replace '\\', '\\\\' -replace '\{', '\{' -replace '\}', '\}') -replace "`r?`n", '\par ') + '}'
$rtfPath = Join-Path $payload 'license.rtf'; [IO.File]::WriteAllText($rtfPath, $rtf, [Text.Encoding]::ASCII)
$licTxt = Join-Path $root 'LICENSE'
# Installer artwork generated from the NeoDM icon (original artwork, no third-party images): UI banner 493x58, welcome/exit dialog 493x312.
Add-Type -AssemblyName System.Drawing
$IconFile = Join-Path $root 'src\NT.App\Assets\NT.ico'
if (-not (Test-Path -LiteralPath $IconFile)) { throw "Missing installer icon: $IconFile" }
function New-InstallerBitmap([string]$Path, [int]$W, [int]$H, [bool]$Dialog) {
    $icon = New-Object System.Drawing.Icon($IconFile, 48, 48)
    $bmp = New-Object System.Drawing.Bitmap($W, $H, [System.Drawing.Imaging.PixelFormat]::Format24bppRgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'; $g.TextRenderingHint = 'ClearTypeGridFit'
    $g.Clear([System.Drawing.Color]::White)
    if ($Dialog) {
        $panel = New-Object System.Drawing.Drawing2D.LinearGradientBrush((New-Object System.Drawing.Rectangle(0, 0, 164, $H)), [System.Drawing.Color]::FromArgb(31, 41, 55), [System.Drawing.Color]::FromArgb(37, 99, 235), 90)
        $g.FillRectangle($panel, 0, 0, 164, $H)
        $g.DrawIcon($icon, (New-Object System.Drawing.Rectangle(58, 40, 48, 48)))
        $f = New-Object System.Drawing.Font('Segoe UI', 20, [System.Drawing.FontStyle]::Bold)
        $g.DrawString('N&T', $f, [System.Drawing.Brushes]::White, 55, 96)
        $f.Dispose(); $panel.Dispose()
    } else {
        $g.DrawIcon($icon, (New-Object System.Drawing.Rectangle(($W - 56), 5, 48, 48)))
        $bar = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(37, 99, 235))
        $g.FillRectangle($bar, 0, ($H - 3), $W, 3); $bar.Dispose()
    }
    $g.Dispose(); $icon.Dispose(); $bmp.Save($Path, [System.Drawing.Imaging.ImageFormat]::Bmp); $bmp.Dispose()
}
$BannerBmp = Join-Path $payload 'banner.bmp'; $DialogBmp = Join-Path $payload 'dialog.bmp'
New-InstallerBitmap $BannerBmp 493 58 $false
New-InstallerBitmap $DialogBmp 493 312 $true
$out = Join-Path $root 'artifacts'; New-Item -ItemType Directory -Force $out | Out-Null
$msi = Join-Path $out 'N&T-Setup.msi'
& wix build (Join-Path $inst 'NT.wxs') -arch x64 -ext WixToolset.UI.wixext -ext WixToolset.Util.wixext -o $msi `
  -d AppDir=$AppDir -d HostDir=$HostDir -d ExtDir=$ExtDir -d FfExtDir=$FfExtDir -d CrxFile=$Crx -d AppExe=$AppExe -d ExtId=$extId -d Version=$version `
  -d LicenseRtf=$rtfPath -d LicenseTxt=$licTxt -d IconFile=$IconFile -d BannerBmp=$BannerBmp -d DialogBmp=$DialogBmp -d PolicyDefault=$PolicyDefault -bindpath $inst
if ($LASTEXITCODE -ne 0) { throw 'wix build failed' }
Remove-Item -Recurse -Force $payload
Write-Host "Built $msi (version $version)"
Write-Host ("SHA256 " + (Get-FileHash -Algorithm SHA256 $msi).Hash)
# Release assets for the self-updater (docs/UPDATES.md): versioned installer name + SHA256SUMS.txt in "hash *name" form.
$versioned = Join-Path $out "N&T-Setup-$version.msi"; Copy-Item -LiteralPath $msi -Destination $versioned -Force
$dotVersioned = Join-Path $out "N.T-Setup-$version.msi"; Copy-Item -LiteralPath $msi -Destination $dotVersioned -Force
$dotMsi = Join-Path $out "N.T-Setup.msi"; Copy-Item -LiteralPath $msi -Destination $dotMsi -Force
$legacyMsi = Join-Path $out 'NeoDM-Setup.msi'; Copy-Item -LiteralPath $msi -Destination $legacyMsi -Force
$legacyVersioned = Join-Path $out "NeoDM-Setup-$version.msi"; Copy-Item -LiteralPath $msi -Destination $legacyVersioned -Force
$hash = (Get-FileHash -Algorithm SHA256 $versioned).Hash.ToLowerInvariant()
$sumLines = @(
    "$hash *N&T-Setup-$version.msi",
    "$hash *N&T-Setup.msi",
    "$hash *N.T-Setup-$version.msi",
    "$hash *N.T-Setup.msi",
    "$hash *NeoDM-Setup-$version.msi",
    "$hash *NeoDM-Setup.msi"
)
$sumsFile = Join-Path $out 'SHA256SUMS.txt'
[IO.File]::WriteAllText($sumsFile, (($sumLines -join "`r`n") + "`r`n"), (New-Object Text.UTF8Encoding($false)))

# Sync to Cloudflare public updates directory if present
$publicUpdates = Join-Path $root 'public\updates'
if (Test-Path -LiteralPath $publicUpdates) {
    Copy-Item -LiteralPath $sumsFile -Destination (Join-Path $publicUpdates 'SHA256SUMS.txt') -Force
    $versionJsonPath = Join-Path $publicUpdates 'version.json'
    # Release notes: the top CHANGELOG.md section for this version (docs/VERSIONING.md requires one).
    $bodyText = "### What's new in N&T $version"
    $changelogPath = Join-Path $root 'CHANGELOG.md'
    if (Test-Path -LiteralPath $changelogPath) {
        $cl = [IO.File]::ReadAllText($changelogPath, [Text.Encoding]::UTF8)
        $clMatch = [regex]::Match($cl, "(?ms)## \[$([regex]::Escape($version))\].*?(?=(?:`r?`n## \[|\Z))")
        if ($clMatch.Success -and $clMatch.Value.Trim().Length -gt 0) {
            $bodyText = $clMatch.Value.Trim()
        }
    }
    # Asset URLs stay relative: the Worker resolves them against the request host, so the
    # same file works on workers.dev, a custom domain and local `wrangler dev`.
    $versionObj = @{
        tag_name = "v$version"
        name = "N&T $version"
        body = $bodyText
        html_url = "https://github.com/NovaKohai/N-T/releases/tag/v$version"
        published_at = (Get-Date).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ")
        assets = @(
            @{ name = "N&T-Setup-$version.msi"; browser_download_url = "/updates/N&T-Setup-$version.msi"; size = (Get-Item -LiteralPath $versioned).Length },
            @{ name = "SHA256SUMS.txt"; browser_download_url = "/updates/SHA256SUMS.txt"; size = (Get-Item -LiteralPath $sumsFile).Length }
        )
    }
    $json = ($versionObj | ConvertTo-Json -Depth 5).Replace("\u0026", "&").Replace("\u0027", "'")
    [IO.File]::WriteAllText($versionJsonPath, $json, (New-Object Text.UTF8Encoding($false)))
    Write-Host "Synced release assets to public/updates (version $version)"
}
Write-Host "Release assets: $msi, $versioned and SHA256SUMS.txt"

