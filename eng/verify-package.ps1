<#
.SYNOPSIS
    Checks a GDK.Net NuGet package and its adjacent .snupkg without an installed GDK.
.DESCRIPTION
    Exits nonzero on invalid packages. -ReportPath writes JSON evidence on success or failure.
    Reads managed metadata without loading or running the packaged assemblies.

    -TelemetryMode off (the default) rejects the Microsoft.Xbox.Telemetry client files. Use upload
    for a GdkNetTelemetry=true build: it requires exactly the client and its three CRT forwarders
    under runtimes/win-x64/native/. See docs/initialization-telemetry.md.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateNotNullOrEmpty()]
    [string] $PackagePath,
    [ValidateNotNullOrEmpty()]
    [string] $ExpectedVersion,
    [ValidateNotNullOrEmpty()]
    [string] $ReportPath,
    [ValidateSet('off', 'upload')]
    [string] $TelemetryMode = 'off'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not ('GdkNetPackageMetadata' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

public static class GdkNetPackageMetadata
{
    public static string ReadEdition(Stream input)
    {
        using var buffer = new MemoryStream();
        input.CopyTo(buffer);
        buffer.Position = 0;
        using var pe = new PEReader(buffer);
        if (!pe.HasMetadata || pe.PEHeaders.CorHeader == null ||
            (pe.PEHeaders.CorHeader.Flags & CorFlags.ILOnly) == 0)
            throw new InvalidDataException("Expected a managed IL assembly, not a native DLL.");
        var metadata = pe.GetMetadataReader();
        var assembly = metadata.GetAssemblyDefinition();
        if (metadata.GetString(assembly.Name) != "GDK.Net")
            throw new InvalidDataException("Expected assembly name GDK.Net.");
        foreach (var handle in assembly.GetCustomAttributes())
        {
            var attribute = metadata.GetCustomAttribute(handle);
            if (attribute.Constructor.Kind != HandleKind.MemberReference) continue;
            var constructor = metadata.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
            if (constructor.Parent.Kind != HandleKind.TypeReference) continue;
            var type = metadata.GetTypeReference((TypeReferenceHandle)constructor.Parent);
            if (metadata.GetString(type.Namespace) != "System.Reflection" ||
                metadata.GetString(type.Name) != "AssemblyMetadataAttribute") continue;
            var blob = metadata.GetBlobReader(attribute.Value);
            if (blob.ReadUInt16() != 1) continue;
            if (blob.ReadSerializedString() == "GdkEdition") return blob.ReadSerializedString();
        }
        throw new InvalidDataException("Missing GdkEdition assembly metadata.");
    }

    public static void CheckPdb(Stream input, Stream assemblyInput)
    {
        using var buffer = new MemoryStream();
        input.CopyTo(buffer);
        buffer.Position = 0;
        using var provider = MetadataReaderProvider.FromPortablePdbStream(buffer);
        var metadata = provider.GetMetadataReader();
        if (metadata.DebugMetadataHeader == null)
            throw new InvalidDataException("Expected a portable PDB.");
        var id = new BlobContentId(metadata.DebugMetadataHeader.Id);
        using var assemblyBuffer = new MemoryStream();
        assemblyInput.CopyTo(assemblyBuffer);
        assemblyBuffer.Position = 0;
        using var pe = new PEReader(assemblyBuffer);
        foreach (var entry in pe.ReadDebugDirectory())
        {
            if (entry.Type != DebugDirectoryEntryType.CodeView) continue;
            var codeView = pe.ReadCodeViewDebugDirectoryData(entry);
            if (codeView.Guid == id.Guid && entry.Stamp == id.Stamp && codeView.Age == 1) return;
        }
        throw new InvalidDataException("Portable PDB does not match the managed assembly.");
    }
}
'@
}

function Read-Nuspec {
    param([IO.Compression.ZipArchive] $Archive)
    $specs = @($Archive.Entries | Where-Object { $_.FullName -cmatch '^[^/]+\.nuspec$' })
    if ($specs.Count -ne 1) { throw 'Expected exactly one root .nuspec file.' }
    $reader = [IO.StreamReader]::new($specs[0].Open())
    try { [xml] $xml = $reader.ReadToEnd() }
    finally { $reader.Dispose() }
    $metadata = $xml.SelectSingleNode('/*[local-name()="package"]/*[local-name()="metadata"]')
    if ($null -eq $metadata) { throw 'Missing nuspec metadata.' }
    return $metadata
}

function Read-Field {
    param([Xml.XmlElement] $Metadata, [string] $Name)
    $node = $Metadata.SelectSingleNode("*[local-name()='$Name']")
    if ($null -eq $node -or [string]::IsNullOrWhiteSpace($node.InnerText)) {
        throw "Missing nuspec $Name."
    }
    return $node.InnerText
}

function Get-Asset {
    param([IO.Compression.ZipArchive] $Archive, [string] $Name)
    $entry = $Archive.GetEntry($Name)
    if ($null -eq $entry -or $entry.Length -eq 0) { throw "Missing or empty required asset '$Name'." }
    return $entry
}

$telemetryFiles = @('Microsoft.Xbox.Telemetry.dll', 'msvcp140_app.dll', 'vcruntime140_app.dll', 'vcruntime140_1_app.dll')
$telemetryEntries = @($telemetryFiles | ForEach-Object { "runtimes/win-x64/native/$_" })

function Check-Entries {
    param([IO.Compression.ZipArchive] $Archive, [string[]] $AllowedDlls, [string[]] $AllowedNative = @())
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($entry in $Archive.Entries) {
        $name = $entry.FullName
        if (-not $seen.Add($name)) { throw "Duplicate package entry '$name'." }
        if ($name.Contains('\') -or $name -match '(^/|(^|/)\.\.(/|$))') {
            throw "Invalid package entry path '$name'."
        }
        if ($name -cin $AllowedNative) { continue }
        if ([IO.Path]::GetFileName($name) -in $telemetryFiles) {
            throw "Telemetry client file '$name' is not allowed in telemetry mode '$TelemetryMode'."
        }
        if (($name -match '\.dll$' -and $name -cnotin $AllowedDlls) -or
            $name -match '(^|/)runtimes/[^/]+/native/|\.(exe|so|dylib|lib|a|msixvc|cab|msi)$') {
            throw "Unwanted native or GDK binary '$name'. Only the required managed GDK.Net.dll assets are allowed."
        }
        if ($name -match '(^|/)GdkRedist\.targets$') {
            throw "GdkRedist.targets is source-only and must not ship in this package: '$name'."
        }
    }
}

$report = [ordered]@{
    schemaVersion = 1
    packagePath = [IO.Path]::GetFullPath($PackagePath)
    symbolPackagePath = $null
    packageId = $null
    version = $null
    gdkEdition = $null
    targetFrameworks = @('net8.0', 'net10.0', 'netstandard2.0')
    gdkRedistTargetsIncluded = $false
    telemetryMode = $TelemetryMode
    success = $false
    errors = @()
}
try {
    if ([IO.Path]::GetExtension($report.packagePath) -cne '.nupkg') { throw 'PackagePath must name a .nupkg file.' }
    $report.symbolPackagePath = [IO.Path]::ChangeExtension($report.packagePath, '.snupkg')
    $pin = Get-Content -LiteralPath (Join-Path $PSScriptRoot '..\.github\gdk-version.json') -Raw | ConvertFrom-Json
    $report.gdkEdition = $pin.edition
    $package = [IO.Compression.ZipFile]::OpenRead($report.packagePath)
    try {
        $report.gdkRedistTargetsIncluded = @($package.Entries | Where-Object { $_.FullName -match '(^|/)GdkRedist\.targets$' }).Count -gt 0
        $dlls = @($report.targetFrameworks | ForEach-Object { "lib/$_/GDK.Net.dll" })
        $allowedNative = if ($TelemetryMode -ceq 'upload') { $telemetryEntries } else { @() }
        Check-Entries $package $dlls $allowedNative
        foreach ($name in $allowedNative) {
            $null = Get-Asset $package $name
        }
        $metadata = Read-Nuspec $package
        $report.packageId = Read-Field $metadata 'id'
        $report.version = Read-Field $metadata 'version'
        if ($report.packageId -cne 'GDK.Net') { throw "Expected package ID GDK.Net; found '$($report.packageId)'." }
        if ($report.version -cnotmatch '^\d+\.\d+\.\d+(?:\.\d+)?(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?$') {
            throw "Invalid package version '$($report.version)'."
        }
        if ($ExpectedVersion -and $report.version -cne $ExpectedVersion) {
            throw "Expected version '$ExpectedVersion'; found '$($report.version)'."
        }
        $license = $metadata.SelectSingleNode('*[local-name()="license"]')
        if ($null -eq $license -or $license.GetAttribute('type') -cne 'expression' -or $license.InnerText -cne 'MIT') {
            throw 'Expected the MIT license expression in nuspec metadata.'
        }
        $readme = Read-Field $metadata 'readme'
        $null = Get-Asset $package $readme
        $repository = $metadata.SelectSingleNode('*[local-name()="repository"]')
        if ($null -eq $repository -or $repository.GetAttribute('type') -cne 'git' -or
            $repository.GetAttribute('url').TrimEnd('/') -cne 'https://github.com/microsoft/XBOX-GDK-dotnet' -or
            $repository.GetAttribute('commit') -cnotmatch '^([0-9a-f]{40}|[0-9a-f]{64})$') {
            throw 'Expected git repository URL and full commit SHA in nuspec metadata.'
        }
        foreach ($tfm in $report.targetFrameworks) {
            $entry = Get-Asset $package "lib/$tfm/GDK.Net.dll"
            $stream = $entry.Open()
            try { $edition = [GdkNetPackageMetadata]::ReadEdition($stream) }
            catch { throw "Invalid managed IL assembly '$($entry.FullName)': $($_.Exception.Message)" }
            finally { $stream.Dispose() }
            if ($edition -cne $pin.edition) { throw "GdkEdition in '$($entry.FullName)' is '$edition'; expected '$($pin.edition)'." }
            $entry = Get-Asset $package "lib/$tfm/GDK.Net.xml"
            $reader = [IO.StreamReader]::new($entry.Open())
            try {
                [xml] $docs = $reader.ReadToEnd()
                if ($null -eq $docs.SelectSingleNode('/doc/assembly/name[text()="GDK.Net"]')) {
                    throw "Expected XML documentation for GDK.Net in '$($entry.FullName)'."
                }
            }
            finally { $reader.Dispose() }
        }
    }
    finally { $package.Dispose() }

    if (-not (Test-Path -LiteralPath $report.symbolPackagePath -PathType Leaf)) {
        throw "Missing matching symbol package '$($report.symbolPackagePath)'."
    }
    $symbols = [IO.Compression.ZipFile]::OpenRead($report.symbolPackagePath)
    try {
        $report.gdkRedistTargetsIncluded = $report.gdkRedistTargetsIncluded -or
            @($symbols.Entries | Where-Object { $_.FullName -match '(^|/)GdkRedist\.targets$' }).Count -gt 0
        Check-Entries $symbols @()
        $symbolMetadata = Read-Nuspec $symbols
        if ((Read-Field $symbolMetadata 'id') -cne $report.packageId -or
            (Read-Field $symbolMetadata 'version') -cne $report.version) {
            throw 'Symbol package ID/version does not match the NuGet package.'
        }
        $assemblies = [IO.Compression.ZipFile]::OpenRead($report.packagePath)
        try {
            foreach ($tfm in $report.targetFrameworks) {
                $entry = Get-Asset $symbols "lib/$tfm/GDK.Net.pdb"
                $stream = $entry.Open()
                $assemblyStream = (Get-Asset $assemblies "lib/$tfm/GDK.Net.dll").Open()
                try { [GdkNetPackageMetadata]::CheckPdb($stream, $assemblyStream) }
                catch { throw "Invalid portable PDB '$($entry.FullName)': $($_.Exception.Message)" }
                finally {
                    $assemblyStream.Dispose()
                    $stream.Dispose()
                }
            }
        }
        finally { $assemblies.Dispose() }
    }
    finally { $symbols.Dispose() }
    $report.success = $true
}
catch {
    $report.errors = @($_.Exception.Message)
    throw "Package verification failed: $($_.Exception.Message)"
}
finally {
    if ($ReportPath) {
        $fullReportPath = [IO.Path]::GetFullPath($ReportPath)
        $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($fullReportPath))
        $report | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $fullReportPath -Encoding utf8
    }
}
Write-Host "Verified GDK.Net $($report.version) and symbols; GDK edition $($report.gdkEdition)."
