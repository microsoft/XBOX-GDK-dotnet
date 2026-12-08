# Initialization telemetry

GDK.Net contains code that can record an initialization event when a developer uses the library
during development. This page tells you what the event contains, when the library records it, how
to stop it, and how the build controls it.

> **Status.** The event is `Microsoft.Gaming.GDKMiddleware.SdkComponentInitialized` 1.0.0. Only
> builds from the internal repository can contain the event code. Public and contributor builds,
> including all builds from this repository with the default settings, contain no telemetry code.

## Which builds contain telemetry code

| Build | Telemetry behavior |
| --- | --- |
| Default build (`GdkNetTelemetry=false`), including public CI and contributor builds | None. The library compiles no telemetry code and does not need the telemetry client. |
| `GdkNetTelemetry=true` | The library makes the event and writes a local preview to the debugger output. It does not upload the event. |
| `GdkNetTelemetry=true` and `GdkNetTelemetryUpload=true` | The library sends the event through the Microsoft Xbox telemetry client. |

## When the library records the event

The library records the event each time one of these calls completes with success:

| Call | `componentId` |
| --- | --- |
| `GameRuntime.Initialize()` or `GameRuntime.Initialize(GameRuntimeOptions?)` | `gdk_net` |
| `PlayFabRuntime.Initialize()` | `gdk_net_playfab` |

It records the event only when all of these conditions are true:

1. The `GDK_NET_SUPPRESS_TELEMETRY` environment variable is not set.
2. The process is not a packaged game (`XPackageIsPackagedProcess()` is false).
3. There is development evidence. One of these must be true:
   - The entry assembly is a Debug build. Its `DebuggableAttribute` disables the JIT optimizer.
   - The title called `GameRuntime.Initialize` with a `GameRuntimeOptions` object.

If the library cannot read the evidence, it does not record the event. Packaged games, and release
builds that do not supply options, never record the event.

The library does not record the event when it loads, and it does not block initialization. When
upload is on, one background thread sends the event. A failure writes a message to the debugger
output only. Telemetry never changes the result of `Initialize`.

## Data in the event

| Field | Value |
| --- | --- |
| `componentId` | `gdk_net` or `gdk_net_playfab` |
| `componentVersion` | The GDK.Net version, for example `2604.4.0` |
| `componentKind` | `3` (engine middleware) |
| `developmentContext` | `3` (other development run) |
| `engineName` | `.NET` |
| `engineVersion` | The .NET runtime version (`Environment.Version`), for example `10.0.1` |
| `gamingRuntimeVersion` | The Gaming Runtime version from `XSystemGetRuntimeInfo()`, if available |
| `gdkBuildSdkVersion` | The GDK edition that the library was compiled against, for example `260404` |

The library omits an optional version that is not 1 to 4 dot-separated numbers, or that is longer
than 32 characters. The event does not contain user identities, device identifiers, file paths,
project names, or game content.

The library also collects the Xbox title ID (`XGameGetXboxTitleId()`) and the PlayFab title ID.
Schema 1.0.0 does not contain these fields, so the library does **not** put them in the event. The
preview shows only whether each ID is present. The library keeps the IDs in memory only.

`PlayFabRuntime.Initialize` does not receive a PlayFab title ID. The library collects the PlayFab
title ID when the title gives it to one of these calls:

- `new PlayFabServiceConfig(apiEndpoint, titleId)`
- `PlayFabMultiplayer.Initialize(titleId)`
- `PartyManager.Initialize(titleId)`
- `PartyXblManager.Initialize(party, titleId)`

The library keeps the last ID that one of these calls accepted. It reads the ID when it builds the
`gdk_net_playfab` event. It does not wait for an ID and does not change when it records the event.
A title usually calls `PlayFabRuntime.Initialize` before these calls, so the preview usually shows
the PlayFab title ID as absent. If the title initializes PlayFab again after one of these calls, the
preview shows the ID as present.

## How to stop telemetry

Set the `GDK_NET_SUPPRESS_TELEMETRY` environment variable to a value that is not empty, before the
title starts:

```powershell
$env:GDK_NET_SUPPRESS_TELEMETRY = "1"
```

Every value that is not empty stops the event, including `0` and `false`. An empty value has no
effect. If the library cannot read the environment, it does not record the event. The upload
thread reads the variable again before it sends the event.

You can also build the library from this repository with the default settings. These builds
contain no telemetry code.

## Console and NativeAOT safety

`GDK.Net.dll` does not import the telemetry client or `combase.dll`. No `DllImport` or
`LibraryImport` declaration names them. With upload on, the library loads the client at run time
and calls it through function pointers:

1. It uses `Microsoft.Xbox.Telemetry.dll` if the process already loaded it.
2. Then it looks in the folder of `GDK.Net.dll`. In a single-file or NativeAOT application, the
   library is part of the application, so the library skips this step.
3. Then it looks in the application folder (`AppContext.BaseDirectory`).

In each folder, it also looks in the `runtimes\win-x64\native\` subfolder. It loads the client by
its full path, so the CRT forwarders load from the same folder.

If it cannot find the client, it does not send the event and the title continues. This is the
result on console, on `arm64`, and for public builds. The library never unloads the client.

On `net8.0` and `net10.0`, the library uses `NativeLibrary.TryLoad` and
`NativeLibrary.TryGetExport`. `netstandard2.0` does not have `NativeLibrary`, so that target uses
`LoadLibraryExW` and `GetProcAddress` with the same search flags. The code uses no reflection and
no COM interop marshalling, so it is NativeAOT-safe.

The client allows one live log manager in each process. The library uses the process-wide mutex
`Local\Microsoft.Gaming.GDKMiddleware.Telemetry.<pid>`, the same name as the Godot addons, so the
two components do not use the client at the same time. If it cannot get the mutex in 5 seconds, it
drops the event. `GameRuntime.Dispose` stops the upload thread last and waits until the thread
ends, up to the runtime teardown limit of 5 seconds. If the worker does not stop in time, the
transport stays stopped and does not start another worker.

## Build contract

`src/GDK.Net/GDK.Net.csproj` defines these MSBuild properties:

| Property | Default | Effect |
| --- | --- | --- |
| `GdkNetTelemetry` | `false` | `true` compiles the event code and packs the telemetry client files. |
| `GdkNetTelemetryUpload` | `false` | `true` compiles the upload transport. It requires `GdkNetTelemetry=true`. |
| `GdkNetXboxTelemetryDir` | `build/packages` | The folder that contains the restored `Microsoft.Xbox.Telemetry` and `Microsoft.VCRTForwarders.140` packages. |

With `GdkNetTelemetry=true`, the build requires these files under `GdkNetXboxTelemetryDir`:

```text
Microsoft.Xbox.Telemetry\build\native\lib\x64\Microsoft.Xbox.Telemetry.dll
Microsoft.VCRTForwarders.140\runtimes\win10-x64\native\release\msvcp140_app.dll
Microsoft.VCRTForwarders.140\runtimes\win10-x64\native\release\vcruntime140_app.dll
Microsoft.VCRTForwarders.140\runtimes\win10-x64\native\release\vcruntime140_1_app.dll
```

If a file is missing, the build fails with an error. The build never changes to the no-op code
without an error. A value other than `true` or `false`, or `GdkNetTelemetryUpload=true` without
`GdkNetTelemetry=true`, also stops the build.

The telemetry package comes from an internal feed. To restore both packages, run:

```powershell
pwsh -NoLogo -NoProfile -File .\eng\fetch-xbox-telemetry.ps1
```

To pack an internal build, use the `eng/pack.ps1` switches. They set the properties above:

```powershell
pwsh eng/pack.ps1 -Telemetry -TelemetryUpload [-XboxTelemetryDir <path>]
```

With `GdkNetTelemetry=true`, the NuGet package contains the 4 files under
`runtimes/win-x64/native/`, so NuGet copies them next to the title. `pack.ps1` then runs
`eng/verify-package.ps1 -TelemetryMode upload`, which requires all 4 files. Without the switch, the
package contains none of them, and `-TelemetryMode off` (the default) fails if one is present.
The package check also reads the compiled `GdkNetTelemetry` and `GdkNetTelemetryUpload` settings
from each assembly. `pack.ps1 -NoBuild` fails before it publishes a package if these settings do
not match the requested switches.
