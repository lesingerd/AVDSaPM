# AVDSaPM — Building, releasing and deploying

## Build a release locally

```powershell
.\build.ps1                       # version from an exact vX.Y.Z tag on HEAD, else <Version> in the csproj
.\build.ps1 -Version 1.2.0        # explicit version
.\build.ps1 -CertificateThumbprint <thumbprint>   # Authenticode-sign the exe (signtool from the Windows SDK)
```

Needs the .NET SDK (any current version) and the .NET Framework 4.7.2 targeting pack (Visual
Studio or Build Tools). Runs in Windows PowerShell 5.1 and PowerShell 7; use PowerShell 7 (`pwsh`)
for the full binary check below.

Steps: build (Release, deterministic) → **path check** → optional signing → smoke test
(`--version`, `--platform`, `--snapshot`) → package. Output in `dist\` (git-ignored):

```
dist\AVDSaPM-<version>\           AVDSaPM.exe, Install-AVDSaPM.ps1, Uninstall-AVDSaPM.ps1,
                                  AVDSaPM.ini.sample, SHA256SUMS.txt, VERSION.txt, README.md, docs\
dist\AVDSaPM-<version>.zip
dist\SHA256SUMS.txt               hashes of the zip and the exe
```

### No build-machine paths in binaries

`Directory.Build.props` makes every project deterministic and maps the repository root to `/_/`
(`PathMap` + `DeterministicSourcePaths`). This covers source paths in the embedded PDB, the PDB
path in the PE header and the SourceLink map the SDK embeds (which otherwise contains the local
clone path). `build.ps1` then scans the exe — raw bytes and, under PowerShell 7, the decompressed
embedded PDB — for the repository path and the user-profile path, and **fails the build** if either
appears. The build also passes only repository-relative paths to the tools.

## Publish a release (GitHub)

`.github/workflows/build.yml` runs `build.ps1` on `windows-latest` for every pull request and push
to `main` (the package is attached to the run as an artifact). Pushing a tag publishes a release:

```powershell
git tag v1.2.0
git push origin v1.2.0
```

The `release` job creates GitHub release `v1.2.0` with `AVDSaPM-1.2.0.zip` and `SHA256SUMS.txt`
and generated release notes. The tag version wins over the csproj version.

## Deploy

All methods run `Install-AVDSaPM.ps1` from the extracted package, elevated. It is idempotent
(re-running upgrades in place and keeps settings), logs to `%ProgramData%\AVDSaPM\install.log`
and returns:

| Exit code | Meaning |
|---|---|
| 0 | Installed / upgraded, service running |
| 5 | Not elevated |
| 10 | .NET Framework 4.7.2+ missing |
| 11 | Package incomplete / exe hash mismatch / ConfigFile missing |
| 20 | Configuration or install step failed |
| 21 | Service not running after install |

Parameters: `-SharePath`, `-SessionAgent Tray|Headless|Off`, `-Platform auto|Azure|AzureLocal|OnPrem`,
`-ConfigFile <ini>` (merged), `-Settings @{ Key = value }`, `-WaitForHeartbeat`.

### Interactive / remote PowerShell

```powershell
Expand-Archive AVDSaPM-1.2.0.zip C:\Temp\AVDSaPM
C:\Temp\AVDSaPM\Install-AVDSaPM.ps1 -SharePath \\fileserver\diag$\avdsapm

# many hosts
Invoke-Command -ComputerName (Get-Content hosts.txt) -ScriptBlock {
    & C:\Temp\AVDSaPM\Install-AVDSaPM.ps1 -SharePath \\fileserver\diag$\avdsapm }
```

### Intune (Win32 app)

Wrap the extracted folder with the Microsoft Win32 Content Prep Tool (setup file
`Install-AVDSaPM.ps1`), then:

| Setting | Value |
|---|---|
| Install command | `powershell.exe -ExecutionPolicy Bypass -NoProfile -File .\Install-AVDSaPM.ps1 -SharePath \\fileserver\diag$\avdsapm` |
| Uninstall command | `powershell.exe -ExecutionPolicy Bypass -NoProfile -File .\Uninstall-AVDSaPM.ps1 -RemoveFiles` |
| Install behavior | System |
| Detection rule | File `%ProgramFiles%\AVDSaPM\AVDSaPM.exe`, version ≥ the packaged version (or service `AVDSaPM` exists) |
| Return codes | 0 success; others failure (see table above) |

### Configuration Manager / GPO startup script

Same command line as Intune, run as SYSTEM from a share or a copied folder. For a GPO computer
startup script, point to `Install-AVDSaPM.ps1` on a share readable by *Domain Computers* with the
parameters above; it is safe to run at every boot.

### Golden image

Install in the image with `-SessionAgent Tray`; the service starts on every host created from it.
Data folders are per host (`<root>\<HOST>\...`), so cloned hosts do not collide.

## Uninstall

```powershell
.\Uninstall-AVDSaPM.ps1                        # remove service, stop agents, keep files and data
.\Uninstall-AVDSaPM.ps1 -RemoveFiles -RemoveData
```

Data already mirrored to the share is never deleted by the uninstaller.
