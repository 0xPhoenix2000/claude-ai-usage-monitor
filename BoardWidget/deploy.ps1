# Builds the Claude AI Usage widget (ARM64) and registers it with Windows as a
# development package, so it appears in the Widgets board's "Add widgets" list.
# Needs: .NET SDK, Developer Mode on. Re-run after any code change.
$ErrorActionPreference = 'Stop'
$src = $PSScriptRoot
# Installed outside OneDrive (on-demand sync could remove the files Windows runs)
# and outside AppData (writes there from a packaged app, such as a terminal inside
# the Claude desktop app, are redirected to that app's private storage).
$dest = Join-Path $env:USERPROFILE 'Apps\ClaudeAIUsageWidget'

# Stop a running copy so its files can be replaced. The package is updated in place
# (not uninstalled), so a widget pinned on the board stays pinned.
Get-Process ClaudeAIUsageWidget -ErrorAction SilentlyContinue | Stop-Process -Force

dotnet publish "$src\BoardWidget.csproj" -c Release -r win-arm64 --self-contained true -o $dest
if ($LASTEXITCODE -ne 0) { throw 'build failed' }

# Use the newest Windows App Runtime 1.8 already installed as the minimum version.
$rt = Get-AppxPackage -Name 'Microsoft.WindowsAppRuntime.1.8' |
    Where-Object { $_.Architecture -eq 'Arm64' -and $_.IsFramework } |
    Sort-Object { [version]$_.Version } | Select-Object -Last 1
if (-not $rt) { throw 'Windows App Runtime 1.8 (ARM64) is not installed' }

$manifest = (Get-Content "$src\Package\AppxManifest.xml" -Raw).Replace('__RUNTIME_MIN_VERSION__', $rt.Version)
$target = "$dest\AppxManifest.xml"
$current = if (Test-Path $target) { (Get-Content $target -Raw).Trim() } else { '' }
if ($current -ne $manifest.Trim()) {
    # Windows locks the manifest of a registered package; a changed manifest needs a
    # reinstall (settings kept), after which the widget has to be pinned again.
    $old = Get-AppxPackage -Name 'ClaudeAIUsage.Widget'
    if ($old) {
        Write-Host 'Package manifest changed: reinstalling. Pin the widget again afterwards.'
        $old | Remove-AppxPackage -PreserveApplicationData
    }
    Set-Content -Path $target -Value $manifest -Encoding UTF8
}
New-Item -ItemType Directory -Force "$dest\Images", "$dest\Public" | Out-Null

# Draw the icons and the preview picture (once; they are locked while registered).
Add-Type -AssemblyName System.Drawing
function New-Badge([int]$w, [int]$h, [string]$text, [string]$file) {
    if (Test-Path $file) { return }
    $bmp = New-Object System.Drawing.Bitmap $w, $h
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'; $g.TextRenderingHint = 'AntiAliasGridFit'
    $g.Clear([System.Drawing.Color]::Transparent)
    $brush = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(217, 119, 87))
    $r = [int]($w / 5)
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $path.AddArc(0, 0, $r * 2, $r * 2, 180, 90); $path.AddArc($w - 1 - $r * 2, 0, $r * 2, $r * 2, 270, 90)
    $path.AddArc($w - 1 - $r * 2, $h - 1 - $r * 2, $r * 2, $r * 2, 0, 90); $path.AddArc(0, $h - 1 - $r * 2, $r * 2, $r * 2, 90, 90)
    $path.CloseFigure(); $g.FillPath($brush, $path)
    $font = New-Object System.Drawing.Font 'Segoe UI', ([float]($h * 0.42)), ([System.Drawing.FontStyle]::Bold), ([System.Drawing.GraphicsUnit]::Pixel)
    $sf = New-Object System.Drawing.StringFormat; $sf.Alignment = 'Center'; $sf.LineAlignment = 'Center'
    $g.DrawString($text, $font, [System.Drawing.Brushes]::White, (New-Object System.Drawing.RectangleF 0, 0, $w, $h), $sf)
    $bmp.Save($file, [System.Drawing.Imaging.ImageFormat]::Png); $g.Dispose(); $bmp.Dispose()
}
New-Badge 44 44 '%' "$dest\Images\Square44x44Logo.png"
New-Badge 150 150 '%' "$dest\Images\Square150x150Logo.png"
New-Badge 50 50 '%' "$dest\Images\StoreLogo.png"
New-Badge 300 304 '82%' "$dest\Images\Screenshot.png"

Add-AppxPackage -Register "$dest\AppxManifest.xml" -ForceApplicationShutdown
Get-AppxPackage -Name 'ClaudeAIUsage.Widget' | Select-Object Name, Version, Architecture, Status
