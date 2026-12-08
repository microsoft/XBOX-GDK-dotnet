#Requires -Version 7
<#
.SYNOPSIS
    Downloads the Microsoft.Xbox.Telemetry client packages that internal GDK.Net builds use.

.DESCRIPTION
    Fetches Microsoft.Xbox.Telemetry from the internal `gaming` Azure Artifacts feed (authenticated
    with the signed-in Azure CLI account) and Microsoft.VCRTForwarders.140 from nuget.org. Then it
    extracts both under build\packages\, the default GdkNetXboxTelemetryDir.

    Only builds with GdkNetTelemetry=true need these packages, and those builds fail when the
    packages are missing. Public and contributor builds keep GdkNetTelemetry=false and do not need
    this script. See docs/initialization-telemetry.md.
#>
[CmdletBinding()]
param(
    [ValidateNotNullOrEmpty()]
    [string] $TelemetryVersion = '0.7.0.261112001',
    [ValidateNotNullOrEmpty()]
    [string] $ForwardersVersion = '1.0.7',
    [ValidateNotNullOrEmpty()]
    [string] $Destination = (Join-Path $PSScriptRoot '..\build\packages')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Expand-Package([string] $Uri, [hashtable] $Headers, [string] $Target) {
    $nupkg = Join-Path ([IO.Path]::GetTempPath()) ([IO.Path]::GetRandomFileName() + '.zip')
    try {
        Invoke-WebRequest -Uri $Uri -Headers $Headers -OutFile $nupkg
        if (Test-Path $Target) { Remove-Item -Recurse -Force $Target }
        Expand-Archive -Path $nupkg -DestinationPath $Target
    }
    finally {
        Remove-Item -Force -ErrorAction SilentlyContinue $nupkg
    }
}

$token = az account get-access-token --resource 499b84ac-1321-427f-aa17-267ca6975798 --query accessToken -o tsv
if ($LASTEXITCODE -ne 0 -or -not $token) {
    throw 'Could not get an Azure DevOps token. Run `az login` with an account that can read the gaming feed.'
}

New-Item -ItemType Directory -Force -Path $Destination | Out-Null
$Destination = (Resolve-Path $Destination).Path

Expand-Package `
    -Uri "https://pkgs.dev.azure.com/microsoft/_apis/packaging/feeds/gaming/nuget/packages/Microsoft.Xbox.Telemetry/versions/$TelemetryVersion/content?api-version=7.1-preview.1" `
    -Headers @{ Authorization = "Bearer $token" } `
    -Target (Join-Path $Destination 'Microsoft.Xbox.Telemetry')

# The telemetry DLL imports the Store CRT; unpackaged desktop hosts need the forwarders beside it.
Expand-Package `
    -Uri "https://www.nuget.org/api/v2/package/Microsoft.VCRTForwarders.140/$ForwardersVersion" `
    -Headers @{} `
    -Target (Join-Path $Destination 'Microsoft.VCRTForwarders.140')

Write-Host "Microsoft.Xbox.Telemetry packages extracted to $Destination. Build with -p:GdkNetTelemetry=true (and -p:GdkNetXboxTelemetryDir=$Destination for a nondefault path)."
