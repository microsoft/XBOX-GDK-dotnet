# Building GDK.Net

This guide covers building, testing, running and packaging the repository.

## Prerequisites

| To do this | You need |
|---|---|
| Build the library, run the unit tests | .NET SDK 10.0.x. **No GDK install required.** |
| Run anything against the Gaming Runtime | An installed Microsoft GDK (edition `260404`), a dev-unlocked Windows machine, and an account signed in to the XBOX app |
| Package a title (`makepkg`) | The GDK, for `%GameDK%bin\makepkg.exe` |
| Re-generate interop or PlayFab bindings | The GDK, plus MSVC v143+ / Windows SDK (for `dumpbin.exe`) and Python 3 |
| Publish with NativeAOT (`-Aot`) | The MSVC toolchain: ILC shells out to `link.exe` |

The projection is **Windows-only**. See [`../README.md`](../README.md) for the authoritative
supported-runtime, architecture and toolchain matrix.

### Why no GDK is needed to build

The raw P/Invoke layer under `src/GDK.Net/Interop/` is **checked in**, not generated at build time.
The GDK headers and import libraries are inputs to the *generators* in `eng/`, which are run
deliberately and whose output is committed. Consequently `dotnet restore`, `dotnet build` and
`dotnet test` need no GDK, which is what lets hosted CI (`windows-latest`) build this repo.

The GDK is only needed to **run**, because `xgameruntime.thunks.dll` and the XSAPI/PlayFab redist
DLLs are copied next to the output by `eng/packaging/GdkRedist.targets` from `%GameDKCoreLatest%`.

If `%GameDKCoreLatest%` is set, its final folder must be a six-digit edition in this branch's
family. A different family stops the app build before native DLLs are copied. To build without
an installed GDK, unset the variable in the current process:

```powershell
Remove-Item Env:GameDKCoreLatest -ErrorAction SilentlyContinue
```

Local run and packaging scripts require a GDK from the branch family. Binding generators require
the exact pinned edition. See [Edition checks](gdk-edition.md#edition-checks) and
[Choose a branch](branching-and-gdk-support.md#choose-a-branch).

## Build and test

From the repository root:

```powershell
dotnet restore
dotnet build -c Release
dotnet test -c Release --no-build
```

The solution is `GDK.Net.slnx`. `src/GDK.Net/GDK.Net.csproj` multi-targets
`net8.0;net10.0;netstandard2.0`, so a single build compiles three times: see
[`architecture.md`](architecture.md) for what actually differs between them.

### Leave out a target framework

An official build can leave out a .NET version that is out of support, for example when its
build policy does not accept an end-of-life runtime. The repository continues to support all of
its target frameworks. Use this override only for that build.

Set the MSBuild property `GdkNetTargetFrameworks` to the frameworks to keep. `Directory.Build.targets`
applies it to each multi-target project in `GDK.Net.slnx`. Each project keeps only the frameworks
that it supports and that are in the list. Restore then does not resolve assets for the other
frameworks. When the property is empty, nothing changes. If a project supports none of the
frameworks, the build stops with an error. `tests/GDK.Net.Tests` has one target framework, so the
override does not change it.

Escape the `;` as `%3B`. This form works in PowerShell and in `cmd.exe`:

```powershell
dotnet restore GDK.Net.slnx -p:GdkNetTargetFrameworks=net10.0%3Bnetstandard2.0
dotnet build GDK.Net.slnx -c Release --no-restore -p:GdkNetTargetFrameworks=net10.0%3Bnetstandard2.0
dotnet test GDK.Net.slnx -c Release --no-build -p:GdkNetTargetFrameworks=net10.0%3Bnetstandard2.0
```

MSBuild also reads environment variables as properties. The NuGet package tests start new
`dotnet pack` commands, and a `-p:` value does not go to them. Thus, to run the full test suite
without a framework, also set the environment variable. In the variable, use a plain `;`:

```powershell
$env:GdkNetTargetFrameworks = 'net10.0;netstandard2.0'
```

To pack and check the package with the same frameworks, see
[The NuGet package](#the-nuget-package).

### Warnings are errors

`Directory.Build.props` sets `TreatWarningsAsErrors=true` for every project in the repo. This is
deliberate and load-bearing: it is what makes the AOT, trim and single-file analyzers
(`IL2xxx`/`IL3xxx`) block a change that reintroduces reflection or runtime-generated marshalling
stubs, and what keeps the XML documentation complete. Do not suppress it globally.

### Package feeds

`NuGet.config` defaults to the public registry so that outside-contributor clones and
GitHub-hosted CI work. Microsoft-internal developers can uncomment the `msfeedproxy` source:

```xml
<add key="msfeedproxy" value="https://packagefeedproxy.microsoft.io/nuget/v3/index.json" protocolVersion="3" />
```

Hosted CI cannot reach Microsoft-internal package feeds, which is why the public registry is the
default rather than an opt-out.

If restore fails with `NU1100`/`NU1603` naming `Microsoft.NET.ILLink.Tasks`, the feed in use cannot
serve the ILLink package that the AOT analyzers pull in. Build without them:

```powershell
dotnet build -c Release -p:GdkNetEnableAotAnalyzers=false
```

This only disables the *analyzers*. The AOT contract is still enforced for real by
`eng/package.ps1 -Aot`, which runs the actual ILC compilation.

### Continuous integration

`.github/workflows/ci.yml` runs on each push and pull request to `main` and to each
`release/**` branch. You can also start it manually. The job name is `PR gates`. Do not change
this name, because the branch rules require a check with this name.

The job runs on `windows-latest`. It does not use a GDK or a signed-in account. It does these
steps in this sequence:

1. Restore, build and test the solution in Release. GitHub Actions sets `CI=true`, so the build
   is a `ContinuousIntegrationBuild`.
2. Publish the live harness with NativeAOT, and make sure that the output is a native executable.
3. Read the package version that MSBuild calculates for the branch. Pack that build with
   `eng/pack.ps1 -NoBuild`, then check it with `eng/verify-package.ps1 -ExpectedVersion`.
   See [The NuGet package](#the-nuget-package).
4. Upload the `.nupkg`, the `.snupkg`, and `verification.json` as the `nuget-package` workflow
   artifact. The upload also runs when a step before it fails.

CI does not publish the package. CI also does not run the packaged test tiers, because they need
an installed GDK. See [Packaged test tiers](#packaged-test-tiers).

## Running against the Gaming Runtime

A GDK title is normally packaged, registered and launched by AUMID. For day-to-day work that is
unnecessary, on PC, a `MicrosoftGame.config` beside the executable supplies the same identity, so
the app can simply be run:

```powershell
pwsh eng/run-local.ps1                          # the live harness
pwsh eng/run-local.ps1 -Project Sample          # the readable XUser demo
pwsh eng/run-local.ps1 -Project PlayFabSample   # the readable PlayFab demo
pwsh eng/run-local.ps1 -Project MultiplayerHarness
pwsh eng/run-local.ps1 -Aot                     # the NativeAOT build
pwsh eng/run-local.ps1 -NoRun                   # publish only, to copy to a test machine
```

`run-local.ps1` produces a self-contained directory that runs on another dev-unlocked machine with
no SDK, no runtime install and no registration.

What it does *not* exercise is the packaged execution environment itself: installation into
`WindowsApps`, the package's own identity, and launch by the shell. That is what the packaged path
is for.

## Packaging

```powershell
pwsh eng/package.ps1                    # layout + genmap + validate
pwsh eng/package.ps1 -Pack              # also produce the .msixvc (slow)
pwsh eng/package.ps1 -Aot -Clean        # the NativeAOT configuration
```

Output lands in `artifacts/package/`: `layout/` (publish output plus `MicrosoftGame.config` and
shared `ShellVisuals`), `layout.xml` (the `makepkg genmap` mapping file) and `out/` (the
`makepkg validate` log and the packed `.msixvc`).

`eng/package.ps1` and `eng/run-package-tests.ps1` both require an installed GDK and therefore
cannot run on a hosted CI runner.

### The NuGet package

`eng/package.ps1` builds an MSIXVC *game* package. Use the separate NuGet scripts for the
library. They require PowerShell 7 and .NET SDK 10.0.x, but no GDK or live sandbox:

```powershell
pwsh eng/pack.ps1
pwsh eng/verify-package.ps1 -PackagePath artifacts\nuget\GDK.Net.2604.4.0.nupkg
```

The public script contracts are:

```text
eng/pack.ps1 [-Configuration Release] [-Version <string>] [-OutputDirectory <path>] [-TargetFrameworks <string[]>] [-NoBuild]
             [-Telemetry] [-TelemetryUpload] [-XboxTelemetryDir <path>]
eng/verify-package.ps1 -PackagePath <nupkg> [-ExpectedVersion <string>] [-ReportPath <json>] [-TargetFrameworks <string[]>]
                       [-TelemetryMode off|upload]
```

`pack.ps1` packs only `src/GDK.Net/GDK.Net.csproj`. The default version comes from the
repository MSBuild metadata. The default output is `artifacts\nuget` under the repository root.
Other relative paths use the caller's current directory. The script sets
`ContinuousIntegrationBuild=true`, checks the new packages, and prints the two final output paths:
`GDK.Net.<version>.nupkg` and `GDK.Net.<version>.snupkg`. A command error, a missing output, or
a failed package check stops the script with a nonzero exit code.

CI uses the version that MSBuild calculates. To pack a build with a different version, first build
all three library targets in Release. Then pack the existing artifacts with `-Version`:

```powershell
dotnet build src\GDK.Net\GDK.Net.csproj -c Release -p:ContinuousIntegrationBuild=true
pwsh eng/pack.ps1 -NoBuild -Version 2604.4.0-ci.123 -OutputDirectory artifacts\nuget
pwsh eng/verify-package.ps1 -PackagePath artifacts\nuget\GDK.Net.2604.4.0-ci.123.nupkg `
    -ExpectedVersion 2604.4.0-ci.123 -ReportPath artifacts\nuget\verification.json
```

`-NoBuild` does not restore or compile. With this switch, `-Version` changes the package
version only. Assembly versions and Source Link data remain those of the prior build. Build
from the same source revision before packing. Without `-NoBuild`, `-Version` also applies to
the build.

`pack.ps1 -TargetFrameworks` sets `GdkNetTargetFrameworks` (see
[Leave out a target framework](#leave-out-a-target-framework)). Each value must be a framework
of the library. Otherwise the script stops. `pack.ps1` gives the frameworks that MSBuild
calculates to the package check. To pack and check a package without `net8.0`:

```powershell
pwsh eng/pack.ps1 -TargetFrameworks net10.0,netstandard2.0 -OutputDirectory artifacts\nuget
pwsh eng/verify-package.ps1 -PackagePath artifacts\nuget\GDK.Net.2604.4.0.nupkg `
    -TargetFrameworks net10.0,netstandard2.0 -ReportPath artifacts\nuget\verification.json
```

With `-NoBuild`, build the same frameworks first, with the same override.

`verify-package.ps1` checks the package ID and version, a nonempty managed `GDK.Net.dll` and
XML documentation under each expected `lib/<framework>` folder, the MIT
license expression, the included README, and the public git repository URL and commit SHA.
`-TargetFrameworks` sets the expected frameworks. The default is `net8.0`, `net10.0` and
`netstandard2.0`. Each archive must contain exactly the expected `lib/` folders. The verifier
rejects all other `lib/` folders.
It reads the pinned `GdkEdition` from each assembly without loading or running it.
The adjacent `.snupkg` must have the same ID and version and a matching portable PDB for each
target. The verifier compares each PDB ID with the assembly's debug directory.
Native libraries, GDK binaries, and extra DLLs are not allowed in either archive.
The required managed DLLs are allowed.

The telemetry switches are for internal builds only. `-Telemetry` and `-TelemetryUpload` set the
`GdkNetTelemetry` and `GdkNetTelemetryUpload` MSBuild properties, and `-XboxTelemetryDir` sets
`GdkNetXboxTelemetryDir`. With `GdkNetTelemetry=true`, the package also contains the
Microsoft.Xbox.Telemetry client and its three CRT forwarders under `runtimes/win-x64/native/`, and
`pack.ps1` verifies with `-TelemetryMode upload`. That mode requires exactly those 4 files. The
default mode, `off`, fails if one of them is in the package. Public CI uses the defaults. See
[Initialization telemetry](initialization-telemetry.md).

`eng/packaging/GdkRedist.targets` is **source-only**: it does not ship in this NuGet package.
The scripts do not copy installed GDK binaries. Titles must supply separately licensed native
runtime files. The MSIXVC title scripts remain separate and still require an installed GDK.

The verifier exits nonzero with an error on failure. `-ReportPath` writes UTF-8 JSON on success
or package-check failure. Report schema version 1 includes `success`, `errors`, `packagePath`,
`symbolPackagePath`, `packageId`, `version`, `gdkEdition`, `targetFrameworks` (the expected
frameworks), `gdkRedistTargetsIncluded`, and `telemetryMode`. An unavailable field is `null`. A report write error also stops the
script. The report is pipeline evidence, not a package signature or a live-runtime test.

Run the offline fixtures and real pack/verify entry-point tests with:

```powershell
dotnet test tests\GDK.Net.Tests\GDK.Net.Tests.csproj -c Release --filter FullyQualifiedName~NuGetPackageTests
```

### Packaged test tiers

```powershell
pwsh eng/run-package-tests.ps1                                     # Layout + Msixvc (default)
pwsh eng/run-package-tests.ps1 -Tier Layout,Msixvc,Register -Restore
```

The tiers are ordered by invasiveness. `Layout` and `Msixvc` only write to `artifacts/`.
**`Register` and `Install` modify the machine**: they loose-register or install the package,
launch the title and read back the JSON report the harness writes. Pass `-Restore` to undo this,
and `-PriorPackage` to reinstall the title whose identity the harness borrows.

These are manual, local-only tests. CI does not run them. See
[Continuous integration](#continuous-integration).

## Generation and verification tooling

| Script | Purpose |
|---|---|
| `eng/generate-interop.ps1` | ClangSharp generation of the raw interop layer into the git-ignored `eng/Generated/`. See [`../eng/README.md`](../eng/README.md). |
| `eng/generate-playfab.ps1` | Regenerates the PlayFab projection from the installed headers. Use `-SkipExports` to reuse `eng/playfab/exports.json` on a machine without `dumpbin.exe`. |
| `eng/api-coverage.ps1` | Diffs each native DLL's export table against the entry points bound in `src/GDK.Net/Interop`. The cheapest answer to "what is left?" |
| `eng/generate-docs.ps1` | Regenerates the [API reference](api/) with docfx, then lays it out by area. |
| `eng/api-layout.ps1` | The layout pass on its own: moves docfx's flat output into one folder per namespace and writes every index. Safe to re-run on an already-laid-out tree. |
| `eng/update-learn-index.ps1` | Refreshes `eng/gdk-learn-index.json` from the published GDK table of contents, which is what the area indexes link out to. |

## Regenerating the API reference

The reference under [`docs/api/`](api/) is generated from the XML documentation comments in the
source and **committed**. Regenerate it after any public API change:

```powershell
dotnet tool restore
pwsh eng/generate-docs.ps1
```

`GDK.Net.Tests` contains a drift check that fails when the committed output no longer matches what
the generator produces. The check skips itself when docfx is not restored, so it cannot break a
build on a machine without the tool.

### How the reference is laid out

docfx writes one flat folder of `GDK.Net.<Namespace>.<Type>.md` pages. GitHub truncates any folder
listing at 1,000 entries, and the projection is past that, so `generate-docs.ps1` finishes by
calling `eng/api-layout.ps1`, which:

1. moves each page into a folder named for its namespace, from `eng/api-areas.json`
   (`GDK.Net.PlayFab.Party` becomes `docs/api/PlayFab/Party/`, and a namespace with no entry gets a
   folder derived from its name);
2. rewrites every inter-page link and the `toc.yml` hrefs to the new relative paths;
3. writes a `README.md` in each folder listing every type with its kind, its summary, and a link to
   the matching GDK reference page on Microsoft Learn, resolved through `eng/gdk-learn-index.json`;
4. writes the root [`docs/api/README.md`](api/README.md) index of areas.

The pass is idempotent: it re-derives namespaces from the page headings and normalises link targets
before recomputing them, so running it twice changes nothing. To re-run the layout alone, without
docfx:

```powershell
pwsh eng/api-layout.ps1
```

Editing `eng/api-areas.json` is how you change a folder name, an area title, an area summary, or
the GDK families an area cross-links to.

## Related guides

- [Getting started](getting-started.md): initialising the runtime and signing in a user.
- [Architecture](architecture.md): layering, target frameworks and the AOT contract.
- [Changing the GDK edition](gdk-edition.md): the re-pin procedure and minimum version.
- [API reference](api/), every public type and member.
