# GDK engineering tools

## Backport fixes

Use `pwsh eng/backport.ps1 -PullRequest <number>` after a PR merges into `main`.
The script opens one backport PR for each branch in `.github/release-branches.json`.
An empty list makes no changes. It needs Git, PowerShell 7, and an authenticated GitHub CLI
with push access. It uses a separate worktree and keeps it if an error occurs.
See [Backport fixes](../docs/branching-and-gdk-support.md#backport-fixes) for repeat runs,
conflicts, and recovery. The offline tests are in `tests/GDK.Net.Tests/BackportTests.cs`.

## NuGet packaging

Use `pack.ps1` for the library NuGet package, not `package.ps1`. The latter builds an MSIXVC
title package and needs an installed GDK.

```powershell
pwsh eng/pack.ps1
pwsh eng/pack.ps1 -Configuration Release -Version 2604.4.0-ci.123 -OutputDirectory artifacts\nuget -NoBuild
pwsh eng/verify-package.ps1 -PackagePath artifacts\nuget\GDK.Net.2604.4.0-ci.123.nupkg `
    -ExpectedVersion 2604.4.0-ci.123 -ReportPath artifacts\nuget\verification.json
```

`pack.ps1 [-Configuration Release] [-Version <string>] [-OutputDirectory <path>] [-TargetFrameworks <string[]>] [-NoBuild]`
uses the repository version and `artifacts\nuget` by default. It sets
`ContinuousIntegrationBuild=true` and prints the `.nupkg` and `.snupkg` paths after verification.
`-NoBuild` needs existing artifacts for all packed targets in the selected configuration.
The version override then changes package metadata only, not the existing assemblies.
`-TargetFrameworks` packs only the given frameworks, for example `net10.0,netstandard2.0`.
Use it only for an official build that must leave out an out-of-support .NET version.

`verify-package.ps1 -PackagePath <nupkg> [-ExpectedVersion <string>] [-ReportPath <json>] [-TargetFrameworks <string[]>]`
checks the managed assets, metadata, pinned GDK edition and adjacent symbol package.
`-TargetFrameworks` sets the exact `lib/` folders. The default is `net8.0,net10.0,netstandard2.0`.
It rejects native binaries. Neither script needs an installed GDK or a live sandbox.
Internal builds add `pack.ps1 -Telemetry [-TelemetryUpload] [-XboxTelemetryDir <path>]` and
`verify-package.ps1 -TelemetryMode upload`; `fetch-xbox-telemetry.ps1` restores the client
packages from an internal feed. See
[Initialization telemetry](../docs/initialization-telemetry.md).
Both exit nonzero on errors. See [Building](../docs/building.md#the-nuget-package) for the full
contract, JSON evidence format and offline tests. `packaging/GdkRedist.targets` remains source-only.

## Interop generation

This folder contains the checked-in tooling for generating the raw `GDK.Net.Interop` layer from the Microsoft GDK C/C++ headers. It does not hand-author or check in generated bindings.

## Usage

```powershell
.\eng\generate-interop.ps1 -Clean
```

The script resolves `%GameDKCoreLatest%`, discovers the latest installed Windows SDK and MSVC include directories, restores the local `ClangSharpPInvokeGenerator` tool, expands `eng\GDK.Net.rsp` into `eng\obj\GDK.Net.effective.rsp`, and writes generated C# files to `eng\Generated\`.

Use `-WhatIf` for a dry run, or `-NoInstall` to skip local tool restore/install.

## Known-good version

- `ClangSharpPInvokeGenerator` NuGet package: `21.1.8.4`
- Tool output reports: `ClangSharp P/Invoke Binding Generator version 21.1.8`
- Validated against GDK edition `260404` from `%GameDKCoreLatest%\windows\include`

When the GDK edition is re-pinned, update `%GameDKCoreLatest%`, rerun the script, review the diff in `eng\Generated\`, and only then decide whether generated output should be moved into the source tree.

## Relationship to the checked-in interop layer

`src/GDK.Net/Interop/` is currently **hand-authored** and transcribed directly from the headers; its
signatures were cross-checked against this generator's output. The generator is kept here as the
verification and refresh mechanism for that hand-authored layer.

Generated output is written to the git-ignored `eng\Generated\` and is **not compiled into the
project**. Note that it declares the same native type names (`XAsyncBlock`, `XUserAddOptions`, …) in
the same `GDK.Net.Interop` namespace, so it cannot simply be added to `GDK.Net.csproj` alongside the
hand-authored files: adopting it means replacing them, not supplementing them.

## Current validation

Generation succeeds on the reference Windows machine. The latest run produced 43 C# files in `eng\Generated\`; spot checks found `XUserAddAsync`, `XUserGetGamertag`, `XGameRuntimeInitialize`, and `XTaskQueueCreate`. Deprecated `XUserGetMsaTokenSilently*` members are excluded.
