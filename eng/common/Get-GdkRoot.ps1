[CmdletBinding()]
param(
    [string] $Root = $env:GameDKCoreLatest,
    [switch] $RequirePinnedEdition,
    # For out-of-process callers that decode the captured output as UTF-8.
    [switch] $Utf8Output
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

if ($Utf8Output) {
    [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
}

$metadataPath = Join-Path $PSScriptRoot '..\..\.github\gdk-version.json'
$metadata = Get-Content -LiteralPath $metadataPath -Raw | ConvertFrom-Json
if ($metadata.family -cnotmatch '^[0-9]{4}$' -or
    $metadata.edition -cnotmatch '^[0-9]{6}$' -or
    -not $metadata.edition.StartsWith($metadata.family, [StringComparison]::Ordinal)) {
    throw "Invalid GDK family or edition in '$metadataPath'."
}

if ([string]::IsNullOrWhiteSpace($Root)) {
    throw 'GameDKCoreLatest is not set. Set it to the installed Microsoft GDK edition root. See docs/branching-and-gdk-support.md.'
}

$gdkRoot = [IO.Path]::GetFullPath($Root).TrimEnd('\', '/')
$edition = [IO.Path]::GetFileName($gdkRoot)
$guidance = "See docs/branching-and-gdk-support.md. Use the matching release/<YYMM> branch for an older GDK family; main supports the newest family."
if ($edition -cnotmatch '^[0-9]{6}$' -or
    -not $edition.StartsWith($metadata.family, [StringComparison]::Ordinal)) {
    throw "Installed GDK edition '$edition' at '$gdkRoot' does not match branch family '$($metadata.family)'. $guidance"
}

if ($RequirePinnedEdition -and $edition -cne $metadata.edition) {
    throw "Installed GDK edition '$edition' is in branch family '$($metadata.family)', but this tool requires pinned edition '$($metadata.edition)' for reproducible output. $guidance"
}

if (-not (Test-Path -LiteralPath $gdkRoot -PathType Container)) {
    throw "GDK edition root '$gdkRoot' does not exist. Set GameDKCoreLatest to an installed edition."
}

$gdkRoot
