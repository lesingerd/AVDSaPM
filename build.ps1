<#
.SYNOPSIS
    Builds, smoke-tests and packages an AVDSaPM release.

.DESCRIPTION
    Produces dist\AVDSaPM-<version>\ (exe, install / uninstall scripts, configuration template,
    docs) plus dist\AVDSaPM-<version>.zip and dist\SHA256SUMS.txt.

    Version: -Version, else an exact git tag vX.Y.Z on HEAD, else <Version> in the csproj.
    Works in Windows PowerShell 5.1 and PowerShell 7. Needs the .NET SDK (any current version) and
    the .NET Framework 4.7.2 targeting pack (included with Visual Studio / Build Tools).

.EXAMPLE
    .\build.ps1
.EXAMPLE
    .\build.ps1 -Version 1.2.0 -CertificateThumbprint 0123ABCD... -TimestampUrl http://timestamp.digicert.com
#>
[CmdletBinding()]
param(
    [string]$Version,
    [string]$OutDir,
    [switch]$RegenerateIcon,
    [switch]$SkipSmokeTest,
    # Optional Authenticode signing with a certificate from the CurrentUser\My or LocalMachine\My store.
    [string]$CertificateThumbprint,
    [string]$TimestampUrl = 'http://timestamp.digicert.com'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = $PSScriptRoot
# Everything below runs from the repository root and hands relative paths to the tools, so no
# path of the build machine is passed into the build (Directory.Build.props maps the rest to /_/).
Push-Location $root
[Environment]::CurrentDirectory = $root
if (-not $OutDir) { $OutDir = 'dist' }
$OutDir = [IO.Path]::GetFullPath($OutDir)
$proj = 'src\AVDSaPM\AVDSaPM.csproj'

function Rel([string]$p) {
    $full = [IO.Path]::GetFullPath($p)
    if ($full.StartsWith($root.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) { return $full.Substring($root.TrimEnd('\').Length + 1) }
    return $full
}
function Step($m) { Write-Host "==> $m" -ForegroundColor Cyan }
function Fail($m) { Write-Host "ERROR: $m" -ForegroundColor Red; Pop-Location; exit 1 }

# ---------------------------------------------------------------- version
if (-not $Version) {
    $tag = $null
    try { $tag = (& git describe --tags --exact-match HEAD 2>$null) } catch { }
    if ($tag -and $tag -match '^v?(\d+\.\d+\.\d+)$') { $Version = $Matches[1] }
    else { $Version = ([xml](Get-Content $proj -Raw)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1 }
}
if ($Version -notmatch '^\d+\.\d+\.\d+$') { Fail "Version '$Version' is not X.Y.Z" }
$commit = ''
try { $commit = (& git rev-parse --short HEAD 2>$null) } catch { }
Step "AVDSaPM $Version $(if ($commit) { "($commit)" })"

$pkgName = "AVDSaPM-$Version"
$stage = Join-Path $OutDir $pkgName
$binOut = Join-Path $OutDir "_build\$Version"
foreach ($d in @($stage, $binOut)) { if (Test-Path $d) { Remove-Item $d -Recurse -Force } }
New-Item -ItemType Directory -Force -Path $stage, $binOut | Out-Null

# ---------------------------------------------------------------- icon
if ($RegenerateIcon) {
    Step 'Regenerating icon'
    & dotnet run --project 'tools\IconGen\IconGen.csproj' -c Release -- 'src\AVDSaPM\Resources\AVDSaPM.ico' 'docs\screenshots'
    if ($LASTEXITCODE -ne 0) { Fail 'IconGen failed' }
}

# ---------------------------------------------------------------- build
Step 'Building (Release)'
# The SDK appends +<git commit> to the product version (InformationalVersion) by itself.
& dotnet build $proj -c Release -nologo -v minimal -o (Rel $binOut) "-p:Version=$Version"
if ($LASTEXITCODE -ne 0) { Fail 'dotnet build failed' }
$exe = Join-Path $binOut 'AVDSaPM.exe'
if (-not (Test-Path $exe)) { Fail "build produced no $(Rel $exe)" }
$fileVer = (Get-Item $exe).VersionInfo.FileVersion
if (-not $fileVer.StartsWith($Version)) { Fail "exe file version $fileVer does not match $Version" }

# ---------------------------------------------------------------- no build-machine paths in the binary
# Raw PE (ASCII + UTF-16) and, on PowerShell 7, the decompressed embedded PDB (documents, SourceLink,
# compilation options). Fails the build if the repository or user-profile path appears anywhere.
Step 'Checking the binary for build-machine paths'
$needles = @($root.TrimEnd('\'), $root.TrimEnd('\').Replace('\', '/'), $root.TrimEnd('\').Replace('\', '\\'), $env:USERPROFILE) | Where-Object { $_ } | Select-Object -Unique
$bytes = [IO.File]::ReadAllBytes($exe)
$texts = @([Text.Encoding]::ASCII.GetString($bytes), [Text.Encoding]::Unicode.GetString($bytes))
if ($PSVersionTable.PSEdition -eq 'Core') {
    $fs = [IO.File]::OpenRead($exe)
    try {
        $pe = [Reflection.PortableExecutable.PEReader]::new($fs)
        $entry = $pe.ReadDebugDirectory() | Where-Object { $_.Type -eq 'EmbeddedPortablePdb' } | Select-Object -First 1
        if ($entry) {
            $md = $pe.ReadEmbeddedPortablePdbDebugDirectoryData($entry).GetMetadataReader()
            $texts += ($md.Documents | ForEach-Object { $md.GetString($md.GetDocument($_).Name) }) -join "`n"
            $texts += ($md.CustomDebugInformation | ForEach-Object { [Text.Encoding]::UTF8.GetString($md.GetBlobBytes($md.GetCustomDebugInformation($_).Value)) }) -join "`n"
        }
        $cv = $pe.ReadDebugDirectory() | Where-Object { $_.Type -eq 'CodeView' } | Select-Object -First 1
        if ($cv) { $texts += $pe.ReadCodeViewDebugDirectoryData($cv).Path }
    }
    finally { $fs.Dispose() }
}
else { Write-Host '(embedded PDB not inspected on Windows PowerShell 5.1 - run with pwsh for the full check)' -ForegroundColor Yellow }
foreach ($n in $needles) {
    foreach ($t in $texts) { if ($t.IndexOf($n, [StringComparison]::OrdinalIgnoreCase) -ge 0) { Fail "binary contains a build-machine path ($n) - check Directory.Build.props PathMap / DeterministicSourcePaths" } }
}
Write-Host 'no build-machine paths found'

# ---------------------------------------------------------------- sign (optional)
if ($CertificateThumbprint) {
    Step 'Signing'
    $signtool = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\signtool.exe" -ErrorAction SilentlyContinue |
        Sort-Object FullName -Descending | Select-Object -First 1
    if (-not $signtool) { Fail 'signtool.exe not found (install the Windows SDK)' }
    & $signtool.FullName sign /sha1 $CertificateThumbprint /fd SHA256 /tr $TimestampUrl /td SHA256 /d 'AVD Stability and Performance Monitor' $exe
    if ($LASTEXITCODE -ne 0) { Fail 'signing failed' }
    & $signtool.FullName verify /pa $exe | Out-Null
    if ($LASTEXITCODE -ne 0) { Fail 'signature verification failed' }
}

# ---------------------------------------------------------------- smoke test
function Invoke-Exe([string]$file, [string[]]$arguments, [int]$timeoutSec) {
    $out = [IO.Path]::GetTempFileName()
    $argLine = ($arguments | ForEach-Object { if ($_ -match '[\s"]') { '"' + ($_ -replace '"', '\"') + '"' } else { $_ } }) -join ' '
    $p = Start-Process -FilePath $file -ArgumentList $argLine -PassThru -NoNewWindow -RedirectStandardOutput $out
    $null = $p.Handle   # cache the handle so ExitCode is available after WaitForExit(ms)
    if (-not $p.WaitForExit($timeoutSec * 1000)) { try { $p.Kill() } catch { }; Fail "$file $arguments did not finish within $timeoutSec s" }
    $text = Get-Content $out -Raw -ErrorAction SilentlyContinue; Remove-Item $out -ErrorAction SilentlyContinue
    [pscustomobject]@{ ExitCode = $p.ExitCode; Output = "$text" }
}

if (-not $SkipSmokeTest) {
    Step 'Smoke test'
    $r = Invoke-Exe $exe @('--version') 30
    if ($r.ExitCode -ne 0) { Fail "--version exit $($r.ExitCode)" }
    $r = Invoke-Exe $exe @('--platform') 60
    if ($r.ExitCode -ne 0) { Fail "--platform exit $($r.ExitCode)" }
    Write-Host ($r.Output.Trim() -split "`r?`n" | Select-Object -First 1)
    $snapDir = Join-Path ([IO.Path]::GetTempPath()) ("avdsapm-smoke-" + [guid]::NewGuid().ToString('N').Substring(0, 8))
    New-Item -ItemType Directory -Path $snapDir | Out-Null
    try {
        $r = Invoke-Exe $exe @('--snapshot', $snapDir) 240
        if ($r.ExitCode -ne 0) { Fail "--snapshot exit $($r.ExitCode)" }
        $rep = Get-ChildItem $snapDir -Recurse -Filter 'snapshot-*.txt' | Select-Object -First 1
        if (-not $rep) { Fail 'snapshot produced no report' }
        $head = Get-Content $rep.FullName -TotalCount 1
        if ($head -notlike 'AVDSaPM diagnostic snapshot*') { Fail "unexpected snapshot header: $head" }
        Write-Host "snapshot OK ($([math]::Round($rep.Length / 1KB)) KB)"
    }
    finally { Remove-Item $snapDir -Recurse -Force -ErrorAction SilentlyContinue }
}

# ---------------------------------------------------------------- package
Step "Packaging $pkgName"
Copy-Item $exe $stage
Copy-Item 'deploy\Install-AVDSaPM.ps1', 'deploy\Uninstall-AVDSaPM.ps1' $stage
$r = Invoke-Exe $exe @('--write-config', (Join-Path $stage 'AVDSaPM.ini.sample')) 30
if ($r.ExitCode -ne 0 -or -not (Test-Path (Join-Path $stage 'AVDSaPM.ini.sample'))) { Fail 'could not write configuration template' }
New-Item -ItemType Directory -Path (Join-Path $stage 'docs') | Out-Null
Copy-Item 'docs\*.md' (Join-Path $stage 'docs')
Copy-Item 'README.md' $stage
@"
AVDSaPM $Version
commit   $commit
built    $((Get-Date).ToUniversalTime().ToString('yyyy-MM-dd HH:mm')) UTC
signed   $([bool]$CertificateThumbprint)

Install (elevated PowerShell, in this folder):
  .\Install-AVDSaPM.ps1 -SharePath \\fileserver\avdsapm
Portable (no install): run AVDSaPM.exe
"@ | Set-Content (Join-Path $stage 'VERSION.txt') -Encoding UTF8

# the package carries the exe hash so Install-AVDSaPM.ps1 can verify the copy it installs
"{0}  AVDSaPM.exe" -f (Get-FileHash (Join-Path $stage 'AVDSaPM.exe') -Algorithm SHA256).Hash.ToLowerInvariant() | Set-Content (Join-Path $stage 'SHA256SUMS.txt') -Encoding ASCII

$zip = Join-Path $OutDir "$pkgName.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip -CompressionLevel Optimal

$sums = Join-Path $OutDir 'SHA256SUMS.txt'
$lines = foreach ($f in @($zip, (Join-Path $stage 'AVDSaPM.exe'))) {
    "{0}  {1}" -f (Get-FileHash $f -Algorithm SHA256).Hash.ToLowerInvariant(), ($f.Substring($OutDir.Length + 1) -replace '\\', '/')
}
$lines | Set-Content $sums -Encoding ASCII
Remove-Item (Join-Path $OutDir '_build') -Recurse -Force -ErrorAction SilentlyContinue

Step 'Done'
Get-Item $zip, $sums | ForEach-Object { "  {0}  ({1:N0} KB)" -f (Rel $_.FullName), ($_.Length / 1KB) }
Pop-Location
