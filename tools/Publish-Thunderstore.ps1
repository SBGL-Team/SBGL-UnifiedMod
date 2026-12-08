<#
.SYNOPSIS
    Uploads the release zip the build made to Thunderstore with the Thunderstore CLI (tcli).

.DESCRIPTION
    Run after `dotnet build -c Debug -p:Package=true`, before tools\Publish-ApprovedMods.ps1.
    Before uploading it checks that:
      - the zip for this version exists and its manifest.json carries this version
      - that version is not already on Thunderstore (versions can't be replaced or deleted)
    Then asks for confirmation (skip with -Yes) and uploads. Communities and categories come
    from thunderstore.toml. If the upload succeeds it goes straight on to
    tools\Publish-ApprovedMods.ps1 for the same version, which asks its own confirmation
    (skip that step with -SkipApprovedMods). A failed upload stops before the gist is touched.

    The upload token is a Thunderstore service account token (team settings > Service
    Accounts). Keep it in the TCLI_AUTH_TOKEN environment variable, never in the repo:
        [Environment]::SetEnvironmentVariable('TCLI_AUTH_TOKEN', '<token>', 'User')

.EXAMPLE
    pwsh -File tools\Publish-Thunderstore.ps1
    Uploads the zip for the version in manifest.json.
#>
param(
    [string] $Version,
    [string] $File,
    [switch] $Yes,
    [switch] $SkipApprovedMods,
    [string] $ReleaseRoot = 'C:\SBGL-Team',
    [string] $Namespace = 'KingCox22',
    [string] $Name = 'SBGL_UnifiedMod'
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot

if (-not $Version) {
    $Version = (Get-Content -Raw (Join-Path $repoRoot 'manifest.json') | ConvertFrom-Json).version_number
}
if (-not $File) { $File = Join-Path $ReleaseRoot "$Namespace-${Name}_$Version.zip" }
if (-not (Test-Path $File)) { throw "No release zip at $File - build it with: dotnet build -c Debug -p:Package=true" }

$token = $env:TCLI_AUTH_TOKEN
if (-not $token) { $token = [Environment]::GetEnvironmentVariable('TCLI_AUTH_TOKEN', 'User') }
if (-not $token) { throw 'TCLI_AUTH_TOKEN is not set. Create a service account token on Thunderstore (team settings > Service Accounts) and store it with: [Environment]::SetEnvironmentVariable(''TCLI_AUTH_TOKEN'', ''<token>'', ''User'')' }

if (-not (Get-Command tcli -ErrorAction SilentlyContinue)) { throw 'tcli is not installed: dotnet tool install --global tcli' }

# The zip must be the build for this version
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [System.IO.Compression.ZipFile]::OpenRead($File)
try {
    $entry = $zip.Entries | Where-Object { $_.FullName -eq 'manifest.json' } | Select-Object -First 1
    if (-not $entry) { throw "$File has no manifest.json" }
    $reader = New-Object System.IO.StreamReader($entry.Open())
    try { $zipVersion = ($reader.ReadToEnd() | ConvertFrom-Json).version_number } finally { $reader.Dispose() }
} finally { $zip.Dispose() }
if ($zipVersion -ne $Version) { throw "$File contains version $zipVersion, expected $Version" }

# Thunderstore versions are permanent, so never try to upload one twice
$published = @()
try {
    $pkg = Invoke-RestMethod "https://thunderstore.io/api/experimental/package/$Namespace/$Name/"
    $published = @($pkg.latest.version_number)
    # Assign first: PowerShell 7 sends Invoke-RestMethod's JSON array down a pipeline as one
    # object, so filtering it directly matched every package and took their versions as ours.
    $allPackages = Invoke-RestMethod "https://thunderstore.io/c/super-battle-golf/api/v1/package/" -ErrorAction SilentlyContinue
    $v1 = $allPackages | Where-Object { $_.full_name -eq "$Namespace-$Name" } | Select-Object -First 1
    if ($v1) { $published += @($v1.versions.version_number) }
} catch {
    Write-Warning "Couldn't read the published versions from Thunderstore: $($_.Exception.Message)"
}
if ($published -contains $Version) { throw "$Namespace-$Name $Version is already on Thunderstore. Bump the version before uploading." }

$hash = (Get-FileHash -Algorithm SHA256 $File).Hash.ToLowerInvariant()
Write-Host "Uploading $Namespace-$Name $Version"
Write-Host "  file:       $File"
Write-Host "  zip sha256: $hash  (the approved-mods list pins the DLL inside, not this)"
Write-Host "  latest on Thunderstore: $($published | Select-Object -First 1)"

if (-not $Yes) {
    $answer = Read-Host 'Upload to Thunderstore? This cannot be undone. [y/N]'
    if ($answer -notmatch '^(y|yes)$') { Write-Host 'Cancelled.'; exit 1 }
}

Push-Location $repoRoot
try {
    # With --file, tcli takes the name and version from the zip's own manifest.json and
    # refuses the --package-* options.
    & tcli publish --file $File --token $token --config-path (Join-Path $repoRoot 'thunderstore.toml')
    if ($LASTEXITCODE -ne 0) { throw "tcli publish failed with exit code $LASTEXITCODE" }
} finally { Pop-Location }

Write-Host ''
Write-Host "Uploaded $Version. Thunderstore can take a while to make it downloadable."

if ($SkipApprovedMods) {
    Write-Host "Skipped the approved-mods list. Publish it later with: pwsh -File $(Join-Path $PSScriptRoot 'Publish-ApprovedMods.ps1')"
    return
}

# The upload went through, so publish the approved-mods list for the same version. That
# script runs its own checks and asks its own confirmation (or not, with -Yes).
Write-Host ''
Write-Host '=== Publishing the approved-mods list ==='
$approvedArgs = @{ Version = $Version; ReleaseRoot = $ReleaseRoot }
if ($Yes) { $approvedArgs.Yes = $true }
& (Join-Path $PSScriptRoot 'Publish-ApprovedMods.ps1') @approvedArgs
