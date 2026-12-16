<#
.SYNOPSIS
    Installs or upgrades AVDSaPM (service + per-session tray agent) on an AVD session host.

.DESCRIPTION
    Run elevated from the extracted release folder. Safe to run again: an existing installation is
    upgraded in place (service stopped, running agents of the old version closed, exe replaced,
    settings kept, service started).

    Works interactively, from Intune (Win32 app, runs as SYSTEM), Configuration Manager, a GPO
    startup script or remote PowerShell. Progress is logged to %ProgramData%\AVDSaPM\install.log.

    Exit codes: 0 installed / upgraded, 5 not elevated, 10 .NET Framework 4.7.2+ missing,
                11 package incomplete or exe hash mismatch, 20 install step failed,
                21 service did not reach Running.

.PARAMETER SharePath
    UNC path that every record is mirrored to (e.g. \\fileserver\avdsapm). Users and the session
    hosts' computer accounts (DOMAIN\HOST$) need Modify on it.
.PARAMETER SessionAgent
    Tray (default) | Headless | Off - what the service starts in each user session.
.PARAMETER Platform
    auto (default) | Azure | AzureLocal | OnPrem - override hosting-platform detection.
.PARAMETER ConfigFile
    An AVDSaPM.ini whose key=value lines are merged into the installed configuration.
.PARAMETER Settings
    Extra settings as a hashtable, e.g. @{ BlackScreenSeconds = 45; RetentionDays = 30 }.
.PARAMETER WaitForHeartbeat
    Also wait (up to 90 s) for the service's first heartbeat before reporting success.

.EXAMPLE
    .\Install-AVDSaPM.ps1 -SharePath \\fileserver\avdsapm
.EXAMPLE
    powershell.exe -ExecutionPolicy Bypass -File .\Install-AVDSaPM.ps1 -SharePath \\fs\avdsapm -Platform AzureLocal
#>
[CmdletBinding()]
param(
    [string]$SharePath,
    [ValidateSet('Tray', 'Headless', 'Off')][string]$SessionAgent,
    [ValidateSet('auto', 'Azure', 'AzureLocal', 'OnPrem')][string]$Platform,
    [string]$ConfigFile,
    [hashtable]$Settings,
    [switch]$WaitForHeartbeat
)

$ErrorActionPreference = 'Stop'
$ServiceName = 'AVDSaPM'
$InstallDir = Join-Path $env:ProgramFiles 'AVDSaPM'
$DataDir = Join-Path $env:ProgramData 'AVDSaPM'
$IniPath = Join-Path $InstallDir 'AVDSaPM.ini'
$SourceExe = Join-Path $PSScriptRoot 'AVDSaPM.exe'
$LogFile = Join-Path $DataDir 'install.log'

function Write-Log([string]$Message, [string]$Level = 'INFO') {
    $line = '{0:yyyy-MM-dd HH:mm:ss} [{1}] {2}' -f (Get-Date), $Level, $Message
    Write-Host $line
    try { New-Item -ItemType Directory -Force -Path $DataDir | Out-Null; Add-Content -Path $LogFile -Value $line -Encoding UTF8 } catch { }
}
function Exit-With([int]$Code, [string]$Message) {
    Write-Log $Message $(if ($Code -eq 0) { 'INFO' } else { 'ERROR' })
    exit $Code
}

function Set-IniValue([string]$Path, [string]$Key, [string]$Value) {
    $lines = [System.Collections.Generic.List[string]]::new()
    if (Test-Path $Path) { $lines.AddRange([string[]](Get-Content $Path)) }
    $found = $false
    for ($i = 0; $i -lt $lines.Count; $i++) {
        if ($lines[$i] -match '^\s*([^#;=\s][^=]*?)\s*=' -and $Matches[1] -ieq $Key) { $lines[$i] = "$Key=$Value"; $found = $true }
    }
    if (-not $found) { $lines.Add("$Key=$Value") }
    Set-Content -Path $Path -Value $lines -Encoding UTF8
    Write-Log "setting $Key=$Value"
}

Write-Log "---- AVDSaPM install from $PSScriptRoot as $([Security.Principal.WindowsIdentity]::GetCurrent().Name) on $env:COMPUTERNAME"

# ---------------------------------------------------------------- prerequisites
$principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { Exit-With 5 'Run this script from an elevated (administrator) PowerShell.' }

$ndp = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full' -ErrorAction SilentlyContinue
if (-not $ndp -or $ndp.Release -lt 461808) { Exit-With 10 ".NET Framework 4.7.2 or later is required (found release $($ndp.Release))." }

if (-not (Test-Path $SourceExe)) { Exit-With 11 "AVDSaPM.exe not found next to this script ($SourceExe)." }
# Files copied from a downloaded zip carry Mark-of-the-Web; clear it so SmartScreen / policies do not block the service.
Get-ChildItem $PSScriptRoot -File | Unblock-File -ErrorAction SilentlyContinue

$sumFile = Join-Path $PSScriptRoot 'SHA256SUMS.txt'
if (Test-Path $sumFile) {
    $expected = (Get-Content $sumFile | Where-Object { $_ -match '\sAVDSaPM\.exe$' } | Select-Object -First 1) -replace '\s.*$', ''
    $actual = (Get-FileHash $SourceExe -Algorithm SHA256).Hash
    if ($expected -and $expected -ine $actual) { Exit-With 11 "AVDSaPM.exe hash mismatch (expected $expected, got $actual) - package damaged or altered." }
    Write-Log "exe hash verified ($actual)"
}
$sig = Get-AuthenticodeSignature $SourceExe
Write-Log "package version $((Get-Item $SourceExe).VersionInfo.ProductVersion), signature: $($sig.Status)"

$existing = Get-Service $ServiceName -ErrorAction SilentlyContinue
if ($existing) {
    $old = Get-Item (Join-Path $InstallDir 'AVDSaPM.exe') -ErrorAction SilentlyContinue
    Write-Log "upgrading existing installation $(if ($old) { $old.VersionInfo.ProductVersion }) (service $($existing.Status))"
}

# ---------------------------------------------------------------- configuration (written before the service starts)
try {
    New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
    if ($ConfigFile) {
        if (-not (Test-Path $ConfigFile)) { Exit-With 11 "ConfigFile not found: $ConfigFile" }
        foreach ($l in Get-Content $ConfigFile) {
            if ($l -match '^\s*([^#;\[=\s][^=]*?)\s*=\s*(.*)$') { Set-IniValue $IniPath $Matches[1] $Matches[2].Trim() }
        }
    }
    if ($SessionAgent) { Set-IniValue $IniPath 'SessionAgent' $SessionAgent }
    if ($Platform) { Set-IniValue $IniPath 'Platform' $Platform }
    if ($Settings) { foreach ($k in $Settings.Keys) { Set-IniValue $IniPath $k ([string]$Settings[$k]) } }
}
catch { Exit-With 20 "could not write configuration: $($_.Exception.Message)" }

# ---------------------------------------------------------------- install / upgrade (the exe does the service work)
$installArgs = '--install'
if ($SharePath) { $installArgs += ' --share "' + $SharePath.TrimEnd('\') + '"' }
$out = [IO.Path]::GetTempFileName()
try {
    $p = Start-Process -FilePath $SourceExe -ArgumentList $installArgs -PassThru -NoNewWindow -RedirectStandardOutput $out
    $null = $p.Handle   # cache the handle so ExitCode is available after WaitForExit(ms)
    if (-not $p.WaitForExit(180000)) { try { $p.Kill() } catch { }; Exit-With 20 'AVDSaPM.exe --install did not finish within 180 s' }
    Get-Content $out -ErrorAction SilentlyContinue | Where-Object { $_.Trim() } | ForEach-Object { Write-Log "  $_" }
    if ($p.ExitCode -ne 0) { Exit-With 20 "AVDSaPM.exe --install failed with exit code $($p.ExitCode)" }
}
finally { Remove-Item $out -ErrorAction SilentlyContinue }

# ---------------------------------------------------------------- verify
$svc = Get-Service $ServiceName -ErrorAction SilentlyContinue
if (-not $svc) { Exit-With 21 'service was not created' }
try { $svc.WaitForStatus('Running', [TimeSpan]::FromSeconds(60)) } catch { }
$svc.Refresh()
if ($svc.Status -ne 'Running') { Exit-With 21 "service status is $($svc.Status); see the Application event log (source AVDSaPM)" }
Write-Log "service running (start type $($svc.StartType))"

if ($WaitForHeartbeat) {
    $hb = Join-Path $DataDir 'state\service.json'
    $deadline = (Get-Date).AddSeconds(90)
    while ((Get-Date) -lt $deadline -and -not ((Test-Path $hb) -and ((Get-Date) - (Get-Item $hb).LastWriteTime).TotalSeconds -lt 60)) { Start-Sleep 3 }
    if ((Test-Path $hb) -and ((Get-Date) - (Get-Item $hb).LastWriteTime).TotalSeconds -lt 60) { Write-Log 'service heartbeat OK' }
    else { Write-Log 'no service heartbeat within 90 s (service may still be starting)' 'WARN' }
}

# Detected platform, for the record (Azure / Azure Local / other).
try {
    $out = [IO.Path]::GetTempFileName()
    $p = Start-Process -FilePath (Join-Path $InstallDir 'AVDSaPM.exe') -ArgumentList '--platform' -PassThru -NoNewWindow -RedirectStandardOutput $out
    $null = $p.Handle   # cache the handle so ExitCode is available after WaitForExit(ms)
    if ($p.WaitForExit(60000)) { Get-Content $out | Where-Object { $_ -match '^Platform:' } | ForEach-Object { Write-Log $_.Trim() } }
    Remove-Item $out -ErrorAction SilentlyContinue
}
catch { }

Exit-With 0 "AVDSaPM installed in $InstallDir; data in $DataDir\data$(if ($SharePath) { " and $SharePath" })."
