<#
.SYNOPSIS
    Builds and packs the GDK.Net NuGet package and its symbol package. No GDK is required.
.DESCRIPTION
    Uses the repository version unless -Version is set. Relative output paths use the current
    directory. -NoBuild uses existing artifacts for the selected configuration without restore
    or compilation. A version override then changes package metadata, not the existing assemblies.
    -TargetFrameworks packs only the given frameworks (MSBuild property GdkNetTargetFrameworks).
    The package check expects exactly the lib/ folders of the frameworks that MSBuild evaluates.
#>
[CmdletBinding()]
param(
    [ValidateNotNullOrEmpty()]
    [string] $Configuration = 'Release',
    [ValidateNotNullOrEmpty()]
    [string] $Version,
    [ValidateNotNullOrEmpty()]
    [string] $OutputDirectory = (Join-Path $PSScriptRoot '..\artifacts\nuget'),
    [ValidateNotNullOrEmpty()]
    [string[]] $TargetFrameworks,
    [switch] $NoBuild
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$requestedFrameworks = @()
$project = Join-Path $PSScriptRoot '..\src\GDK.Net\GDK.Net.csproj'
$output = [IO.Path]::GetFullPath($OutputDirectory)
$properties = @("-p:Configuration=$Configuration", '-p:ContinuousIntegrationBuild=true')
if ($Version) {
    $properties += "-p:Version=$Version"
}
if ($PSBoundParameters.ContainsKey('TargetFrameworks')) {
    # 'pwsh -File' gives one comma-separated string, so split it here.
    $requestedFrameworks = @($TargetFrameworks -split '[,;]' | ForEach-Object Trim | Where-Object { $_ })
    if ($requestedFrameworks.Count -eq 0) { throw 'TargetFrameworks must name at least one framework.' }
    $properties += '-p:GdkNetTargetFrameworks=' + ($requestedFrameworks -join '%3B')
}

$evaluated = & dotnet msbuild $project -nologo -getProperty:PackageVersion -getProperty:TargetFrameworks @properties
if ($LASTEXITCODE -ne 0) {
    throw "Cannot read PackageVersion and TargetFrameworks from '$project' (dotnet exit code $LASTEXITCODE)."
}
$evaluated = ($evaluated -join "`n" | ConvertFrom-Json).Properties
$packageVersion = $evaluated.PackageVersion.Trim()
if ($packageVersion -cnotmatch '^\d+\.\d+\.\d+(?:\.\d+)?(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?$') {
    throw "Invalid evaluated PackageVersion '$packageVersion'. Set -Version to a NuGet version."
}
$packageFrameworks = @($evaluated.TargetFrameworks -split ';' | Where-Object { $_ })
if ($requestedFrameworks -and (Compare-Object $requestedFrameworks $packageFrameworks)) {
    throw "GDK.Net does not support all of -TargetFrameworks '$($requestedFrameworks -join ',')'. Of these, it supports only: $($packageFrameworks -join ',')."
}

$arguments = @('pack', $project, '--configuration', $Configuration, '--output', $output) + $properties
if ($NoBuild) {
    $arguments += '--no-build'
}

# Use a fresh staging directory so a failed pack cannot return files from an earlier run.
$staging = Join-Path $output ('.pack-' + [Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($staging) | Out-Null
try {
    $arguments[$arguments.IndexOf('--output') + 1] = $staging
    & dotnet @arguments
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet pack failed with exit code $LASTEXITCODE. Build all target frameworks in '$Configuration' before using -NoBuild."
    }

    $packages = @(Get-ChildItem -LiteralPath $staging -Filter '*.nupkg' -File)
    if ($packages.Count -ne 1) {
        throw "Expected one GDK.Net .nupkg in '$staging'; found $($packages.Count)."
    }
    $package = $packages[0]
    $symbols = [IO.Path]::ChangeExtension($package.FullName, '.snupkg')
    if (-not (Test-Path -LiteralPath $symbols -PathType Leaf)) {
        throw "Missing symbol package '$symbols'. Build with portable PDBs and IncludeSymbols=true."
    }
    & (Join-Path $PSScriptRoot 'verify-package.ps1') -PackagePath $package.FullName -ExpectedVersion $packageVersion -TargetFrameworks $packageFrameworks
    foreach ($path in @($package.FullName, $symbols)) {
        $destination = Join-Path $output ([IO.Path]::GetFileName($path))
        Move-Item -LiteralPath $path -Destination $destination -Force
        Write-Output $destination
    }
}
finally {
    Remove-Item -LiteralPath $staging -Recurse -Force
}
