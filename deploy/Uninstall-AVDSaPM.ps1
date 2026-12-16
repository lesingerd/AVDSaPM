<#
.SYNOPSIS
    Removes the AVDSaPM service and stops running agents; optionally deletes program files and data.

.DESCRIPTION
    Run elevated. By default the program folder and all collected data are kept.
    Exit codes: 0 removed, 5 not elevated, 20 removal step failed.

.PARAMETER RemoveFiles
    Also delete %ProgramFiles%\AVDSaPM (exe and AVDSaPM.ini).
.PARAMETER RemoveData
    Also delete %ProgramData%\AVDSaPM (all locally collected data, state and logs). Data already
    mirrored to a network share is not touched.

.EXAMPLE
    .\Uninstall-AVDSaPM.ps1
.EXAMPLE
    .\Uninstall-AVDSaPM.ps1 -RemoveFiles -RemoveData
#>
[CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'Medium')]
param([switch]$RemoveFiles, [switch]$RemoveData)

$ErrorActionPreference = 'Stop'
$ServiceName = 'AVDSaPM'
$InstallDir = Join-Path $env:ProgramFiles 'AVDSaPM'
$DataDir = Join-Path $env:ProgramData 'AVDSaPM'
$LogFile = Join-Path $env:TEMP 'AVDSaPM-uninstall.log'

function Write-Log([string]$Message, [string]$Level = 'INFO') {
    $line = '{0:yyyy-MM-dd HH:mm:ss} [{1}] {2}' -f (Get-Date), $Level, $Message
    Write-Host $line
    try { Add-Content -Path $LogFile -Value $line -Encoding UTF8 } catch { }
}

$principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { Write-Log 'Run this script from an elevated (administrator) PowerShell.' 'ERROR'; exit 5 }

Write-Log "---- AVDSaPM uninstall on $env:COMPUTERNAME"
try {
    $exe = Join-Path $InstallDir 'AVDSaPM.exe'
    if (-not (Test-Path $exe)) { $exe = Join-Path $PSScriptRoot 'AVDSaPM.exe' }
    if (Test-Path $exe) {
        $p = Start-Process -FilePath $exe -ArgumentList '--uninstall' -PassThru -NoNewWindow -Wait
        Write-Log "AVDSaPM.exe --uninstall exit $($p.ExitCode)"
    }
    # Fallback / belt and braces: the service and every AVDSaPM process must be gone.
    if (Get-Service $ServiceName -ErrorAction SilentlyContinue) {
        Stop-Service $ServiceName -Force -ErrorAction SilentlyContinue
        & sc.exe delete $ServiceName | Out-Null
        Write-Log 'service deleted with sc.exe'
    }
    Get-Process AVDSaPM -ErrorAction SilentlyContinue | ForEach-Object { try { $_.Kill(); Write-Log "stopped AVDSaPM pid $($_.Id)" } catch { } }
    Start-Sleep -Seconds 2

    if ($RemoveFiles -and (Test-Path $InstallDir) -and $PSCmdlet.ShouldProcess($InstallDir, 'Delete program folder')) {
        Remove-Item $InstallDir -Recurse -Force
        Write-Log "removed $InstallDir"
    }
    if ($RemoveData -and (Test-Path $DataDir) -and $PSCmdlet.ShouldProcess($DataDir, 'Delete all locally collected AVDSaPM data')) {
        Remove-Item $DataDir -Recurse -Force
        Write-Log "removed $DataDir"
    }
}
catch { Write-Log $_.Exception.Message 'ERROR'; exit 20 }

$kept = @()
if (-not $RemoveFiles -and (Test-Path $InstallDir)) { $kept += $InstallDir }
if (-not $RemoveData -and (Test-Path $DataDir)) { $kept += $DataDir }
Write-Log ("AVDSaPM removed." + $(if ($kept) { " Kept: " + ($kept -join ', ') } else { '' }))
exit 0
