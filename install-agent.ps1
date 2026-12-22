# Instaluje LanAgent na komputerze sterowanym. Uruchom w PowerShell JAKO ADMINISTRATOR z folderu agenta:
#   powershell -ExecutionPolicy Bypass -File .\install-agent.ps1            (instalacja)
#   powershell -ExecutionPolicy Bypass -File .\install-agent.ps1 -Uninstall (usuniecie)
# Opcjonalnie: -User NAZWA  - konto, przy ktorego logowaniu startuje agent (domyslnie zalogowany uzytkownik)
param([switch]$Uninstall, [string]$User)
$ErrorActionPreference = 'Stop'

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Uruchom PowerShell jako administrator.'
}

$target   = Join-Path $env:ProgramFiles 'LanRemote'
$exe      = Join-Path $target 'LanAgent.exe'
$taskName = 'LanRemote Agent'

# zatrzymaj stara wersje
Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue | Unregister-ScheduledTask -Confirm:$false
Get-Process LanAgent -ErrorAction SilentlyContinue | Stop-Process -Force
Get-NetFirewallRule -Group 'LanRemote' -ErrorAction SilentlyContinue | Remove-NetFirewallRule

if ($Uninstall) {
    Start-Sleep -Milliseconds 500
    if (Test-Path $target) { Remove-Item $target -Recurse -Force }
    Write-Host 'LanAgent usuniety.' -ForegroundColor Green
    return
}

$src = $PSScriptRoot
foreach ($f in 'LanAgent.exe', 'config.json') {
    if (-not (Test-Path (Join-Path $src $f))) { throw "Brak $f obok skryptu." }
}
New-Item -ItemType Directory -Force $target | Out-Null
Start-Sleep -Milliseconds 500
Copy-Item (Join-Path $src 'LanAgent.exe') $target -Force
Copy-Item (Join-Path $src 'config.json') $target -Force
# token tylko dla administratorow i SYSTEM + odczyt dla uzytkownikow (agent dziala jako uzytkownik)
icacls (Join-Path $target 'config.json') /inheritance:r /grant 'Administrators:F' /grant 'SYSTEM:F' /grant 'Users:R' | Out-Null

# zapora: tylko sieci prywatne/domenowe
New-NetFirewallRule -Group 'LanRemote' -DisplayName 'LanRemote Agent TCP' -Direction Inbound -Program $exe `
    -Protocol TCP -LocalPort 47800 -Action Allow -Profile Private,Domain | Out-Null
New-NetFirewallRule -Group 'LanRemote' -DisplayName 'LanRemote Agent UDP' -Direction Inbound -Program $exe `
    -Protocol UDP -LocalPort 47801 -Action Allow -Profile Private,Domain | Out-Null

# autostart przy logowaniu, w sesji pulpitu uzytkownika (potrzebne do zrzutow ekranu i myszy)
if (-not $User) {
    $User = (Get-CimInstance Win32_ComputerSystem).UserName
    if (-not $User) { $User = "$env:USERDOMAIN\$env:USERNAME" }
}
$action    = New-ScheduledTaskAction -Execute $exe -WorkingDirectory $target
$trigger   = New-ScheduledTaskTrigger -AtLogOn -User $User
$principalT = New-ScheduledTaskPrincipal -UserId $User -LogonType Interactive -RunLevel Highest
$settings  = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
    -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 999 -RestartInterval (New-TimeSpan -Minutes 1) -MultipleInstances IgnoreNew
Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Principal $principalT -Settings $settings | Out-Null
Start-ScheduledTask -TaskName $taskName
Start-Sleep -Seconds 2

$running = Get-Process LanAgent -ErrorAction SilentlyContinue
$profiles = Get-NetConnectionProfile | ForEach-Object { "$($_.InterfaceAlias)=$($_.NetworkCategory)" }
Write-Host ''
if ($running) { Write-Host "LanAgent dziala (uzytkownik: $User)." -ForegroundColor Green }
else { Write-Host "LanAgent NIE wystartowal - sprawdz $env:LOCALAPPDATA\LanRemote\agent.log" -ForegroundColor Red }
Write-Host "Profile sieci: $($profiles -join ', ')"
if ($profiles -match 'Public') { Write-Host "UWAGA: siec 'Publiczna' - zmien na 'Prywatna', inaczej zapora zablokuje agenta." -ForegroundColor Yellow }
