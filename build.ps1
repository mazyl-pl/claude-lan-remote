# Builds LanAgent.exe, LanMcp.exe, LanPanel.exe and LanRemoteSetup.exe with the C# compiler built into Windows
# (.NET Framework 4.x). The first build generates a random shared token and writes it to both config.json files.
#   powershell -ExecutionPolicy Bypass -File .\build.ps1 [-OutDir <folder>]   (default: .\dist)
param([string]$OutDir)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
if (-not $OutDir) { $OutDir = Join-Path $root 'dist' }
$OutDir = [IO.Path]::GetFullPath($OutDir)
$version = (Get-Content (Join-Path $root 'VERSION') -Raw).Trim()
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) { $csc = "$env:WINDIR\Microsoft.NET\Framework\v4.0.30319\csc.exe" }

$agentDir = Join-Path $OutDir 'agent'
$mcpDir   = Join-Path $OutDir 'mcp'
New-Item -ItemType Directory -Force $agentDir, $mcpDir | Out-Null

$refs = '/r:System.Web.Extensions.dll', '/r:System.Drawing.dll', '/r:System.Windows.Forms.dll', '/r:System.Core.dll'
function Src([string[]]$names) { ($names | ForEach-Object { Join-Path $root "src\$_.cs" }) + "$obj\Version.cs" }

# ikony .ico (PNG w kontenerze ICO) dla plikow exe i skrotow
Add-Type -AssemblyName System.Drawing
function New-Ico([string]$path, [System.Drawing.Color]$color) {
    $bmp = New-Object System.Drawing.Bitmap 64, 64
    $g = [System.Drawing.Graphics]::FromImage($bmp); $g.SmoothingMode = 'AntiAlias'; $s = 2
    $frame = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(40, 44, 52))
    $g.FillRectangle($frame, 2*$s, 4*$s, 28*$s, 19*$s)
    $g.FillRectangle((New-Object System.Drawing.SolidBrush $color), 4*$s, 6*$s, 24*$s, 15*$s)
    $g.FillRectangle($frame, 13*$s, 23*$s, 6*$s, 4*$s); $g.FillRectangle($frame, 8*$s, 27*$s, 16*$s, 3*$s)
    $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::White), (2.2*$s)
    $g.DrawLine($pen, 10*$s, 10*$s, 16*$s, 16*$s); $g.DrawLine($pen, 10*$s, 10*$s, 10*$s, 15*$s); $g.DrawLine($pen, 10*$s, 10*$s, 15*$s, 10*$s)
    $g.Dispose()
    $ms = New-Object IO.MemoryStream; $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png); $png = $ms.ToArray()
    $out = New-Object IO.MemoryStream; $w = New-Object IO.BinaryWriter $out
    $w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]1)
    $w.Write([byte]64); $w.Write([byte]64); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32); $w.Write([uint32]$png.Length); $w.Write([uint32]22); $w.Write($png)
    [IO.File]::WriteAllBytes($path, $out.ToArray())
}
$obj = Join-Path $root 'obj'; New-Item -ItemType Directory -Force $obj | Out-Null
[IO.File]::WriteAllText("$obj\Version.cs", "namespace LanRemote { static class BuildInfo { public const string Version = `"$version`"; } }", (New-Object Text.UTF8Encoding $false))
Write-Host "Wersja $version -> $OutDir"
New-Ico "$obj\agent.ico" ([System.Drawing.Color]::FromArgb(46, 160, 67))
New-Ico "$obj\panel.ico" ([System.Drawing.Color]::FromArgb(47, 111, 235))

& $csc /nologo /optimize+ /target:winexe /platform:anycpu /win32icon:"$obj\agent.ico" /out:"$agentDir\LanAgent.exe" $refs (Src 'Common','UiCommon','Agent','AgentExtras','AgentUi')
if ($LASTEXITCODE) { throw 'Kompilacja LanAgent nie powiodla sie' }
& $csc /nologo /optimize+ /target:exe /platform:anycpu /out:"$obj\LanMcp.exe" $refs (Src 'Common','Client','Mcp','McpExtras')
if ($LASTEXITCODE) { throw 'Kompilacja LanMcp nie powiodla sie' }
& $csc /nologo /optimize+ /target:winexe /platform:anycpu /win32icon:"$obj\panel.ico" /out:"$obj\LanPanel.exe" $refs (Src 'Common','Client','UiCommon','Panel')
if ($LASTEXITCODE) { throw 'Kompilacja LanPanel nie powiodla sie' }
# LanMcp.exe / LanPanel.exe moga byc uruchomione (Claude Code, Panel) - dzialajacy exe da sie przemianowac, ale nie nadpisac
function Deploy([string]$src, [string]$dst) {
    Get-ChildItem "$dst.old-*" -ErrorAction SilentlyContinue | ForEach-Object { try { Remove-Item $_.FullName -Force -ErrorAction Stop } catch {} }
    try { Copy-Item $src $dst -Force -ErrorAction Stop }
    catch {
        Rename-Item $dst ("$dst.old-" + [DateTime]::Now.Ticks)
        Copy-Item $src $dst -Force
        Write-Host "  $([IO.Path]::GetFileName($dst)) byl uruchomiony - nowa wersja zadziala po ponownym uruchomieniu" -ForegroundColor Yellow
    }
}
Deploy "$obj\LanMcp.exe" "$mcpDir\LanMcp.exe"
Deploy "$obj\LanPanel.exe" "$mcpDir\LanPanel.exe"

$utf8 = New-Object Text.UTF8Encoding $false
$mcpCfg = Join-Path $mcpDir 'config.json'
if (Test-Path $mcpCfg) {
    $token = (Get-Content $mcpCfg -Raw | ConvertFrom-Json).token
} else {
    $bytes = New-Object byte[] 32
    [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    $token = [Convert]::ToBase64String($bytes).TrimEnd('=').Replace('+','-').Replace('/','_')
    [IO.File]::WriteAllText($mcpCfg, "{`n  `"token`": `"$token`",`n  `"hosts`": []`n}`n", $utf8)
}
$agentCfg = Join-Path $agentDir 'config.json'
if (-not (Test-Path $agentCfg)) {
    [IO.File]::WriteAllText($agentCfg, "{`n  `"token`": `"$token`",`n  `"name`": `"`"`n}`n", $utf8)
}
Copy-Item (Join-Path $root 'install-agent.ps1') $agentDir -Force
# jednoplikowy instalator agenta (zawiera LanAgent.exe i config.json z tokenem)
$setupExe = Join-Path $OutDir 'LanRemoteSetup.exe'
& $csc /nologo /optimize+ /target:winexe /platform:anycpu /win32icon:"$obj\agent.ico" /win32manifest:"$root\src\setup.manifest" `
    /resource:"$agentDir\LanAgent.exe",LanAgent.exe /resource:"$agentCfg",config.json /out:"$setupExe" $refs (Src 'Common','Setup')
if ($LASTEXITCODE) { throw 'Kompilacja LanRemoteSetup nie powiodla sie' }
Write-Host "Instalator: $setupExe  <- skopiuj TEN plik na komputer sterowany" -ForegroundColor Green
Write-Host "OK. Agent do skopiowania na inne PC: $agentDir" -ForegroundColor Green
Write-Host "Serwer MCP: $mcpDir\LanMcp.exe"
Write-Host "Panel:      $mcpDir\LanPanel.exe"

# skroty do Panelu (pulpit + menu Start)
$sh = New-Object -ComObject WScript.Shell
foreach ($dir in [Environment]::GetFolderPath('Desktop'), (Join-Path ([Environment]::GetFolderPath('Programs')) '')) {
    $lnk = $sh.CreateShortcut((Join-Path $dir 'LanRemote Panel.lnk'))
    $lnk.TargetPath = "$mcpDir\LanPanel.exe"; $lnk.WorkingDirectory = $mcpDir; $lnk.Description = 'LanRemote - komputery w sieci'
    $lnk.Save()
}
