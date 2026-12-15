[CmdletBinding()]
param(
    [string]$Version = "",
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^[0-9a-fA-F]{64}$')]
    [string]$Sha256,
    [string]$OutDir = ""
)

$ErrorActionPreference = "Stop"
$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path

if (-not $Version) {
    $csproj = Get-Content -LiteralPath (Join-Path $RepoRoot "BarTab.csproj") -Raw
    if ($csproj -match '<Version>\s*([^<\s]+)\s*</Version>') {
        $Version = $Matches[1]
    } else {
        throw "Could not read <Version> from BarTab.csproj"
    }
}

$ShaUpper = $Sha256.ToUpperInvariant()
$PackageId = "ExtraPotions.BarTab"
$Url = "https://github.com/ExtraPotions/Bar-Tab/releases/download/v$Version/BarTab.exe"
$ReleaseNotesUrl = "https://github.com/ExtraPotions/Bar-Tab/releases/tag/v$Version"
$Target = if ($OutDir) { $OutDir } else { Join-Path $RepoRoot "publish\winget\manifests\e\ExtraPotions\BarTab\$Version" }

New-Item -ItemType Directory -Path $Target -Force | Out-Null

$versionYaml = @"
# yaml-language-server: `$schema=https://aka.ms/winget-manifest.version.1.9.0.schema.json

PackageIdentifier: $PackageId
PackageVersion: $Version
DefaultLocale: en-US
ManifestType: version
ManifestVersion: 1.9.0
"@

$localeYaml = @"
# yaml-language-server: `$schema=https://aka.ms/winget-manifest.defaultLocale.1.9.0.schema.json

PackageIdentifier: $PackageId
PackageVersion: $Version
PackageLocale: en-US
Publisher: ExtraPotions
PublisherUrl: https://github.com/ExtraPotions
PublisherSupportUrl: https://github.com/ExtraPotions/Bar-Tab/issues
Author: expDARE
PackageName: Bar Tab
PackageUrl: https://github.com/ExtraPotions/Bar-Tab
License: MIT
LicenseUrl: https://github.com/ExtraPotions/Bar-Tab/blob/main/LICENSE
ShortDescription: Live AI usage limits and reset timers on the Windows 11 taskbar for Claude, Codex, Cursor, Antigravity, GitHub Copilot, and more.
Moniker: bartab
Tags:
  - ai
  - usage
  - quota
  - taskbar
  - tray
  - windows-11
ReleaseNotesUrl: $ReleaseNotesUrl
ManifestType: defaultLocale
ManifestVersion: 1.9.0
"@

$installerYaml = @"
# yaml-language-server: `$schema=https://aka.ms/winget-manifest.installer.1.9.0.schema.json

PackageIdentifier: $PackageId
PackageVersion: $Version
InstallerType: portable
Commands:
  - bartab
Installers:
  - Architecture: x64
    InstallerUrl: $Url
    InstallerSha256: $ShaUpper
ManifestType: installer
ManifestVersion: 1.9.0
"@

Set-Content -LiteralPath (Join-Path $Target "$PackageId.yaml") -Value $versionYaml -Encoding UTF8
Set-Content -LiteralPath (Join-Path $Target "$PackageId.locale.en-US.yaml") -Value $localeYaml -Encoding UTF8
Set-Content -LiteralPath (Join-Path $Target "$PackageId.installer.yaml") -Value $installerYaml -Encoding UTF8

Write-Host "Wrote Winget 1.9.0 manifests for $PackageId $Version to $Target"
