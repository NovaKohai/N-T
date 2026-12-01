# N&T browser extension setup: interactive 4-step guided tour for adding the extension
# to Chromium (Chrome / Edge / Brave) or Mozilla Firefox during install or update.

Add-Type -AssemblyName System.Windows.Forms, System.Drawing
[System.Windows.Forms.Application]::EnableVisualStyles()

$baseDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$unpacked = if (Test-Path "$baseDir\extension\unpacked") { "$baseDir\extension\unpacked" }
            elseif (Test-Path "$baseDir\..\extension") { [IO.Path]::GetFullPath("$baseDir\..\extension") }
            elseif (Test-Path "$baseDir\unpacked") { "$baseDir\unpacked" }
            else { "$baseDir\extension" }

$ffUnpacked = if (Test-Path "$baseDir\extension\firefox\manifest.json") { "$baseDir\extension\firefox" }
              elseif (Test-Path "$baseDir\..\dist\firefox\manifest.json") { [IO.Path]::GetFullPath("$baseDir\..\dist\firefox") }
              else { $null }

$crx = if (Test-Path "$baseDir\extension\NeoDM.crx") { "$baseDir\extension\NeoDM.crx" }
       elseif (Test-Path "$baseDir\..\dist\NeoDM.crx") { [IO.Path]::GetFullPath("$baseDir\..\dist\NeoDM.crx") }
       else { $null }

$iconPath = if (Test-Path "$baseDir\Assets\NT.ico") { "$baseDir\Assets\NT.ico" }
            elseif (Test-Path "$baseDir\..\src\NT.App\Assets\NT.ico") { [IO.Path]::GetFullPath("$baseDir\..\src\NT.App\Assets\NT.ico") }
            else { $null }

$browserCatalog = @(
  @{ Id = 'chrome';  Name = 'Google Chrome';   Exe = 'chrome.exe';  Url = 'chrome://extensions' },
  @{ Id = 'edge';    Name = 'Microsoft Edge';  Exe = 'msedge.exe';  Url = 'edge://extensions' },
  @{ Id = 'brave';   Name = 'Brave Browser';   Exe = 'brave.exe';   Url = 'brave://extensions' },
  @{ Id = 'firefox'; Name = 'Mozilla Firefox'; Exe = 'firefox.exe'; Url = 'about:debugging#/runtime/this-firefox' }
)

$detected = @()
foreach ($b in $browserCatalog) {
  $path = (Get-ItemProperty ('HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\' + $b.Exe) -ErrorAction SilentlyContinue).'(default)'
  if (-not $path) { $path = (Get-ItemProperty ('HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\' + $b.Exe) -ErrorAction SilentlyContinue).'(default)' }
  if ($path -and (Test-Path -LiteralPath $path)) {
    $b.Path = $path
    $detected += $b
  }
}

if ($detected.Count -eq 0) {
  $fallbacks = @(
    @{ Id = 'chrome';    Path = "$env:ProgramFiles\Google\Chrome\Application\chrome.exe" },
    @{ Id = 'chrome86';  Path = "${env:ProgramFiles(x86)}\Google\Chrome\Application\chrome.exe"; Target = 'chrome' },
    @{ Id = 'edge';      Path = "${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe" },
    @{ Id = 'brave';     Path = "$env:ProgramFiles\BraveSoftware\Brave-Browser\Application\brave.exe" },
    @{ Id = 'firefox';   Path = "$env:ProgramFiles\Mozilla Firefox\firefox.exe" },
    @{ Id = 'firefox86'; Path = "${env:ProgramFiles(x86)}\Mozilla Firefox\firefox.exe"; Target = 'firefox' }
  )
  foreach ($fb in $fallbacks) {
    if (Test-Path -LiteralPath $fb.Path) {
      $targetId = if ($fb.Target) { $fb.Target } else { $fb.Id }
      $match = $browserCatalog | Where-Object { $_.Id -eq $targetId } | Select-Object -First 1
      if ($match -and ($detected | Where-Object { $_.Id -eq $match.Id }).Count -eq 0) {
        $match.Path = $fb.Path
        $detected += $match
      }
    }
  }
}

# Build Wizard Form
$form = New-Object System.Windows.Forms.Form
$form.Text = "N&T - Browser Extension Guided Tour"
$form.Size = New-Object System.Drawing.Size(540, 460)
$form.StartPosition = "CenterScreen"
$form.FormBorderStyle = "FixedDialog"
$form.MaximizeBox = $false
$form.MinimizeBox = $false
$form.BackColor = [System.Drawing.Color]::White

if ($iconPath -and (Test-Path -LiteralPath $iconPath)) {
  try { $form.Icon = New-Object System.Drawing.Icon($iconPath) } catch {}
} elseif (Test-Path -LiteralPath "$baseDir\NT.exe") {
  try { $form.Icon = [System.Drawing.Icon]::ExtractAssociatedIcon("$baseDir\NT.exe") } catch {}
}

# Header Banner
$headerPanel = New-Object System.Windows.Forms.Panel
$headerPanel.Dock = "Top"
$headerPanel.Height = 76
$headerPanel.BackColor = [System.Drawing.Color]::FromArgb(17, 24, 39)
$form.Controls.Add($headerPanel)

$stepBadge = New-Object System.Windows.Forms.Label
$stepBadge.UseMnemonic = $false
$stepBadge.Text = "Step 1 of 4"
$stepBadge.Font = New-Object System.Drawing.Font("Segoe UI", 8.5, [System.Drawing.FontStyle]::Bold)
$stepBadge.ForeColor = [System.Drawing.Color]::FromArgb(94, 234, 212)
$stepBadge.Location = New-Object System.Drawing.Point(430, 14)
$stepBadge.Size = New-Object System.Drawing.Size(85, 20)
$stepBadge.TextAlign = [System.Drawing.ContentAlignment]::MiddleRight
$headerPanel.Controls.Add($stepBadge)

$titleLabel = New-Object System.Windows.Forms.Label
$titleLabel.UseMnemonic = $false
$titleLabel.Text = "N&T Browser Extension Setup"
$titleLabel.Font = New-Object System.Drawing.Font("Segoe UI", 13, [System.Drawing.FontStyle]::Bold)
$titleLabel.ForeColor = [System.Drawing.Color]::White
$titleLabel.Location = New-Object System.Drawing.Point(18, 12)
$titleLabel.AutoSize = $true
$headerPanel.Controls.Add($titleLabel)

$subtitleLabel = New-Object System.Windows.Forms.Label
$subtitleLabel.UseMnemonic = $false
$subtitleLabel.Text = "Choose which browser(s) you want to set up with N&T:"
$subtitleLabel.Font = New-Object System.Drawing.Font("Segoe UI", 9.5)
$subtitleLabel.ForeColor = [System.Drawing.Color]::FromArgb(209, 213, 219)
$subtitleLabel.Location = New-Object System.Drawing.Point(19, 42)
$subtitleLabel.Size = New-Object System.Drawing.Size(485, 22)
$headerPanel.Controls.Add($subtitleLabel)

# Content Container
$contentPanel = New-Object System.Windows.Forms.Panel
$contentPanel.Location = New-Object System.Drawing.Point(20, 88)
$contentPanel.Size = New-Object System.Drawing.Size(485, 265)
$form.Controls.Add($contentPanel)

# --- Page 1: Browser Selection ---
$page1 = New-Object System.Windows.Forms.Panel
$page1.Dock = "Fill"
$contentPanel.Controls.Add($page1)

$infoLabel = New-Object System.Windows.Forms.Label
$infoLabel.UseMnemonic = $false
$infoLabel.Text = "Select your browser(s) below. Clicking 'Next' will open the extensions page in your browser and copy the extension folder path to your clipboard."
$infoLabel.Font = New-Object System.Drawing.Font("Segoe UI", 9)
$infoLabel.ForeColor = [System.Drawing.Color]::FromArgb(75, 85, 99)
$infoLabel.Location = New-Object System.Drawing.Point(0, 4)
$infoLabel.Size = New-Object System.Drawing.Size(480, 42)
$page1.Controls.Add($infoLabel)

$checkBoxes = @()
$yPos = 54
foreach ($b in $browserCatalog) {
  $isInstalled = ($detected | Where-Object { $_.Id -eq $b.Id }).Count -gt 0
  $cb = New-Object System.Windows.Forms.CheckBox
  $cb.UseMnemonic = $false
  $cb.Text = if ($isInstalled) { "$($b.Name)  (Installed)" } else { "$($b.Name)  (Not detected)" }
  $cb.Font = New-Object System.Drawing.Font("Segoe UI", 9.5)
  $cb.Location = New-Object System.Drawing.Point(10, $yPos)
  $cb.Size = New-Object System.Drawing.Size(440, 26)
  $cb.Checked = $isInstalled -and ($b.Id -eq 'chrome' -or $detected.Count -eq 1)
  $cb.Enabled = $isInstalled
  $cb.Tag = $b
  $page1.Controls.Add($cb)
  $checkBoxes += $cb
  $yPos += 32
}

if (($checkBoxes | Where-Object { $_.Checked }).Count -eq 0) {
  $first = $checkBoxes | Where-Object { $_.Enabled } | Select-Object -First 1
  if ($first) { $first.Checked = $true }
}

$cbClipboard = New-Object System.Windows.Forms.CheckBox
$cbClipboard.UseMnemonic = $false
$cbClipboard.Text = "Copy extension folder path to clipboard automatically"
$cbClipboard.Font = New-Object System.Drawing.Font("Segoe UI", 9)
$cbClipboard.ForeColor = [System.Drawing.Color]::FromArgb(55, 65, 81)
$cbClipboard.Location = [System.Drawing.Point]::new(10, ($yPos + 10))
$cbClipboard.Size = New-Object System.Drawing.Size(440, 24)
$cbClipboard.Checked = $true
$page1.Controls.Add($cbClipboard)

# --- Pages 2-4: Reusable Guided Tour Panel ---
$tourPage = New-Object System.Windows.Forms.Panel
$tourPage.Dock = "Fill"
$tourPage.Visible = $false
$contentPanel.Controls.Add($tourPage)

$tourCard = New-Object System.Windows.Forms.Panel
$tourCard.Location = New-Object System.Drawing.Point(0, 6)
$tourCard.Size = New-Object System.Drawing.Size(485, 175)
$tourCard.BackColor = [System.Drawing.Color]::FromArgb(248, 250, 252)
$tourCard.BorderStyle = [System.Windows.Forms.BorderStyle]::FixedSingle
$tourPage.Controls.Add($tourCard)

$tourHeading = New-Object System.Windows.Forms.Label
$tourHeading.UseMnemonic = $false
$tourHeading.Font = New-Object System.Drawing.Font("Segoe UI", 11, [System.Drawing.FontStyle]::Bold)
$tourHeading.ForeColor = [System.Drawing.Color]::FromArgb(15, 23, 42)
$tourHeading.Location = New-Object System.Drawing.Point(16, 14)
$tourHeading.Size = New-Object System.Drawing.Size(450, 26)
$tourCard.Controls.Add($tourHeading)

$tourBody = New-Object System.Windows.Forms.Label
$tourBody.UseMnemonic = $false
$tourBody.Font = New-Object System.Drawing.Font("Segoe UI", 9.5)
$tourBody.ForeColor = [System.Drawing.Color]::FromArgb(51, 65, 85)
$tourBody.Location = New-Object System.Drawing.Point(16, 46)
$tourBody.Size = New-Object System.Drawing.Size(450, 118)
$tourCard.Controls.Add($tourBody)

$pathLabel = New-Object System.Windows.Forms.Label
$pathLabel.UseMnemonic = $false
$pathLabel.Text = "Extension path:"
$pathLabel.Font = New-Object System.Drawing.Font("Segoe UI", 8.5, [System.Drawing.FontStyle]::Bold)
$pathLabel.ForeColor = [System.Drawing.Color]::FromArgb(71, 85, 105)
$pathLabel.Location = New-Object System.Drawing.Point(0, 192)
$pathLabel.AutoSize = $true
$tourPage.Controls.Add($pathLabel)

$pathBox = New-Object System.Windows.Forms.TextBox
$pathBox.ReadOnly = $true
$pathBox.Font = New-Object System.Drawing.Font("Consolas", 8.5)
$pathBox.Location = New-Object System.Drawing.Point(0, 212)
$pathBox.Size = New-Object System.Drawing.Size(375, 24)
$pathBox.Text = $unpacked
$tourPage.Controls.Add($pathBox)

$btnCopyPath = New-Object System.Windows.Forms.Button
$btnCopyPath.UseMnemonic = $false
$btnCopyPath.Text = "Copy Path"
$btnCopyPath.Font = New-Object System.Drawing.Font("Segoe UI", 8.5)
$btnCopyPath.Location = New-Object System.Drawing.Point(383, 211)
$btnCopyPath.Size = New-Object System.Drawing.Size(100, 26)
$btnCopyPath.Add_Click({
  try {
    [System.Windows.Forms.Clipboard]::SetText($pathBox.Text)
    $btnCopyPath.Text = "Copied!"
  } catch {}
})
$tourPage.Controls.Add($btnCopyPath)

# Bottom Navigation Bar
$btnPanel = New-Object System.Windows.Forms.Panel
$btnPanel.Dock = "Bottom"
$btnPanel.Height = 56
$btnPanel.BackColor = [System.Drawing.Color]::FromArgb(249, 250, 251)
$form.Controls.Add($btnPanel)

$btnBack = New-Object System.Windows.Forms.Button
$btnBack.UseMnemonic = $false
$btnBack.Text = "← Back"
$btnBack.Font = New-Object System.Drawing.Font("Segoe UI", 9)
$btnBack.Size = New-Object System.Drawing.Size(86, 34)
$btnBack.Location = New-Object System.Drawing.Point(20, 11)
$btnBack.Visible = $false
$btnPanel.Controls.Add($btnBack)

$btnNext = New-Object System.Windows.Forms.Button
$btnNext.UseMnemonic = $false
$btnNext.Text = "Next →"
$btnNext.Font = New-Object System.Drawing.Font("Segoe UI", 9.5, [System.Drawing.FontStyle]::Bold)
$btnNext.Size = New-Object System.Drawing.Size(130, 34)
$btnNext.Location = New-Object System.Drawing.Point(300, 11)
$btnNext.BackColor = [System.Drawing.Color]::FromArgb(15, 118, 110)
$btnNext.ForeColor = [System.Drawing.Color]::White
$btnNext.FlatStyle = [System.Windows.Forms.FlatStyle]::Flat
$btnNext.FlatAppearance.BorderSize = 0
$btnPanel.Controls.Add($btnNext)

$btnCancel = New-Object System.Windows.Forms.Button
$btnCancel.UseMnemonic = $false
$btnCancel.Text = "Skip"
$btnCancel.Font = New-Object System.Drawing.Font("Segoe UI", 9)
$btnCancel.Size = New-Object System.Drawing.Size(78, 34)
$btnCancel.Location = New-Object System.Drawing.Point(438, 11)
$btnCancel.DialogResult = [System.Windows.Forms.DialogResult]::Cancel
$btnPanel.Controls.Add($btnCancel)

$form.AcceptButton = $btnNext
$form.CancelButton = $btnCancel

$script:currentStep = 1
$script:browsersOpened = $false

function Update-WizardStep {
  $selectedBrowsers = @($checkBoxes | Where-Object { $_.Checked } | ForEach-Object { $_.Tag })
  $hasChromium = ($selectedBrowsers | Where-Object { $_.Id -ne 'firefox' }).Count -gt 0
  $hasFirefox = ($selectedBrowsers | Where-Object { $_.Id -eq 'firefox' }).Count -gt 0
  $ffTarget = if ($ffUnpacked) { "$ffUnpacked\manifest.json" } else { "dist\firefox\manifest.json" }

  if ($hasFirefox -and -not $hasChromium) {
    $pathBox.Text = $ffTarget
  } else {
    $pathBox.Text = $unpacked
  }
  $btnCopyPath.Text = "Copy Path"
  $stepBadge.Text = "Step $($script:currentStep) of 4"

  switch ($script:currentStep) {
    1 {
      $subtitleLabel.Text = "Choose which browser(s) you want to set up with N&T:"
      $page1.Visible = $true
      $tourPage.Visible = $false
      $btnBack.Visible = $false
      $btnNext.Text = "Next →"
      $btnCancel.Text = "Skip"
    }
    2 {
      $subtitleLabel.Text = "Turn on Developer Mode so your browser can load N&T"
      $page1.Visible = $false
      $tourPage.Visible = $true
      $btnBack.Visible = $true
      $btnNext.Text = "Next →"
      $btnCancel.Text = "Close"
      $tourHeading.Text = "1. Enable Developer Mode"
      if ($hasFirefox -and -not $hasChromium) {
        $tourBody.Text = "In Mozilla Firefox (about:debugging#/runtime/this-firefox):`n`n" +
                         "• Click 'This Firefox' in the left sidebar.`n" +
                         "• Keep this tab open — no extra developer toggle is needed."
      } else {
        $tourBody.Text = "In your browser's Extensions page (just opened):`n`n" +
                         "• Chrome / Brave: Turn ON the 'Developer mode' switch in the top-right corner.`n" +
                         "• Microsoft Edge: Turn ON 'Developer mode' in the left sidebar (or top-right)."
      }
    }
    3 {
      $subtitleLabel.Text = "Load the N&T extension folder into your browser"
      $page1.Visible = $false
      $tourPage.Visible = $true
      $btnBack.Visible = $true
      $btnNext.Text = "Next →"
      $tourHeading.Text = "2. Load Unpacked Extension"
      if ($hasFirefox -and -not $hasChromium) {
        $tourBody.Text = "In 'This Firefox':`n`n" +
                         "1. Click 'Load Temporary Add-on...'.`n" +
                         "2. Paste the copied path (Ctrl+V) into the file dialog and press Enter.`n" +
                         "3. Select manifest.json."
      } else {
        $tourBody.Text = "Now that Developer Mode is ON:`n`n" +
                         "1. Click the 'Load unpacked' button (top-left).`n" +
                         "2. Click the folder address bar or 'Folder:' box, press Ctrl+V to paste the copied path, and press Enter.`n" +
                         "3. Click 'Select Folder'."
      }
    }
    4 {
      $subtitleLabel.Text = "Pin N&T to your toolbar for quick access"
      $page1.Visible = $false
      $tourPage.Visible = $true
      $btnBack.Visible = $true
      $btnNext.Text = "Finish"
      $tourHeading.Text = "3. Pin & Verify Connection"
      $tourBody.Text = "You're almost done!`n`n" +
                       "1. Click the puzzle-piece Extensions icon in your browser toolbar.`n" +
                       "2. Pin 'N&T Integration' so it stays visible.`n" +
                       "3. Click the N&T icon and press 'Test connection' to confirm it links with the desktop app."
    }
  }
}

$btnBack.Add_Click({
  if ($script:currentStep -gt 1) {
    $script:currentStep--
    Update-WizardStep
  }
})

$btnNext.Add_Click({
  if ($script:currentStep -eq 1) {
    $selectedBrowsers = @($checkBoxes | Where-Object { $_.Checked } | ForEach-Object { $_.Tag })
    $hasChromium = ($selectedBrowsers | Where-Object { $_.Id -ne 'firefox' }).Count -gt 0
    $hasFirefox = ($selectedBrowsers | Where-Object { $_.Id -eq 'firefox' }).Count -gt 0

    if ($cbClipboard.Checked) {
      if ($hasFirefox -and -not $hasChromium -and $ffUnpacked -and (Test-Path -LiteralPath "$ffUnpacked\manifest.json")) {
        try { [System.Windows.Forms.Clipboard]::SetText("$ffUnpacked\manifest.json") } catch {}
      } elseif (Test-Path -LiteralPath $unpacked) {
        try { [System.Windows.Forms.Clipboard]::SetText($unpacked) } catch {}
      }
    }

    if (-not $script:browsersOpened) {
      $script:browsersOpened = $true
      if ($hasChromium -or -not $hasFirefox) {
        if (Test-Path -LiteralPath $unpacked) { Start-Process explorer.exe "`"$unpacked`"" }
        if ($crx -and (Test-Path -LiteralPath $crx)) { Start-Process explorer.exe "/select,`"$crx`"" }
      }
      if ($hasFirefox -and $ffUnpacked -and (Test-Path -LiteralPath $ffUnpacked)) {
        Start-Process explorer.exe "`"$ffUnpacked`""
      }
      foreach ($b in $selectedBrowsers) {
        if ($b.Path -and (Test-Path -LiteralPath $b.Path)) {
          Start-Process -FilePath $b.Path -ArgumentList $b.Url
        }
      }
    }

    $script:currentStep = 2
    Update-WizardStep
  } elseif ($script:currentStep -lt 4) {
    $script:currentStep++
    Update-WizardStep
  } else {
    $form.DialogResult = [System.Windows.Forms.DialogResult]::OK
    $form.Close()
  }
})

Update-WizardStep
[void]$form.ShowDialog()
$form.Dispose()
