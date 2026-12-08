// Initialization telemetry: gathers the local evidence after a successful initialization and
// either previews the event (GdkNetTelemetryUpload=false) or queues it for the transport. Compiled
// only when GdkNetTelemetry=true. See docs/initialization-telemetry.md.

using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using GDK.Net.Interop;

namespace GDK.Net.Telemetry;

internal static class InitializationTelemetry
{
    private static int _suppressionUnknownReported;

    // Set by GameRuntime.Initialize so the PlayFab event uses the same development evidence.
    private static volatile bool _initializedWithOptions;

    // PFInitialize takes no title ID, so the ID comes from the PlayFab calls that do take one.
    private static readonly TitleIdSlot PlayFabTitleId = new();

    /// <summary>Called after a successful <c>GameRuntime.Initialize</c>. Never throws.</summary>
    internal static void RecordGameRuntime(bool initializedWithOptions)
    {
        _initializedWithOptions = initializedWithOptions;
        Record(TelemetryEvent.GameRuntimeComponentId, playFabTitleId: string.Empty);
    }

    /// <summary>Called after a successful <c>PlayFabRuntime.Initialize</c>. Never throws.</summary>
    internal static void RecordPlayFab() =>
        Record(TelemetryEvent.PlayFabComponentId, PlayFabTitleId.Value);

    /// <summary>
    /// Called after a successful PlayFab call that takes the title ID (service config, Multiplayer,
    /// Party, Party Xbox Live). Does not send an event. Never throws.
    /// </summary>
    internal static void NotePlayFabTitleId(string titleId) => PlayFabTitleId.Note(titleId);

    /// <summary>Called last in <c>GameRuntime.Dispose</c>. Never throws.</summary>
    internal static void Shutdown()
    {
#if GDK_NET_TELEMETRY_UPLOAD
        TelemetryTransport.Shutdown();
#endif
    }

    /// <summary>
    /// Re-reads the opt-out variable. The transport calls this again just before it sends, so a
    /// title that suppresses telemetry after initialization is still honored.
    /// </summary>
    internal static bool IsSuppressed()
    {
        EnvironmentSuppression suppression = TelemetryEvent.ProcessSuppression();
        if (suppression == EnvironmentSuppression.Unavailable &&
            Interlocked.Exchange(ref _suppressionUnknownReported, 1) == 0)
        {
            DebugOutput(
                "Telemetry suppression state is unknown; initialization telemetry was not sent.");
        }

        return suppression != EnvironmentSuppression.AbsentOrEmpty;
    }

    internal static void DebugOutput(string message)
    {
        try
        {
            TelemetryNative.OutputDebugStringW("[Initialization telemetry] " + message + "\n");
        }
        catch (Exception)
        {
            // Diagnostics are best effort: there is nowhere else to report this.
        }
    }

    private static void Record(string componentId, string playFabTitleId)
    {
        try
        {
            if (IsSuppressed())
            {
                return;
            }

            DevelopmentDecision decision = TelemetryEvent.Classify(new DevelopmentEvidence
            {
                GamingPackage = ReadPackageIdentity(),
                DebugBuild = ReadDebugBuild(),
                InitializedWithOptions = _initializedWithOptions,
            });
            if (!TelemetryEvent.IsEligible(decision))
            {
                return;
            }

            var metadata = new InitializationMetadata
            {
                ComponentId = componentId,
                ComponentVersion = TelemetryBuildInfo.ComponentVersion,
                Decision = decision,
                EngineVersion = ReadEngineVersion(),
                GamingRuntimeVersion = ReadGamingRuntimeVersion(),
                GdkBuildSdkVersion = TelemetryBuildInfo.GdkEdition,
                XboxTitleId = ReadXboxTitleId(),
                PlayFabTitleId = playFabTitleId,
            };

            string? json = TelemetryEvent.ToJson(metadata);
            if (json is null)
            {
                return;
            }

#if GDK_NET_TELEMETRY_UPLOAD
            TelemetryTransport.Enqueue(json);
#else
            DebugOutput(
                "Upload disabled; event preview: " + json +
                " (Xbox title ID " + Presence(metadata.XboxTitleId) +
                ", PlayFab title ID " + Presence(metadata.PlayFabTitleId) + ")");
#endif
        }
        catch (Exception)
        {
            // Telemetry never changes the result of Initialize.
        }
    }

#if !GDK_NET_TELEMETRY_UPLOAD
    private static string Presence(string value) => value.Length == 0 ? "absent" : "present";
#endif

    private static PackageIdentity ReadPackageIdentity()
    {
        try
        {
            return Native.XPackageIsPackagedProcess() != 0
                ? PackageIdentity.Packaged
                : PackageIdentity.Unpackaged;
        }
        catch (Exception)
        {
            return PackageIdentity.Unknown;
        }
    }

    private static bool? ReadDebugBuild()
    {
        try
        {
            Assembly? entry = Assembly.GetEntryAssembly();
            if (entry is null)
            {
                return null;
            }

            // Optimized builds either omit the attribute or leave the JIT optimizer enabled.
            DebuggableAttribute? debuggable = entry.GetCustomAttribute<DebuggableAttribute>();
            return debuggable?.IsJITOptimizerDisabled ?? false;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string ReadEngineVersion()
    {
        Version version = Environment.Version;
        return version.Revision >= 0
            ? TelemetryEvent.JoinVersion((ulong)version.Major, (ulong)version.Minor, (ulong)version.Build, (ulong)version.Revision)
            : version.Build >= 0
                ? TelemetryEvent.JoinVersion((ulong)version.Major, (ulong)version.Minor, (ulong)version.Build)
                : TelemetryEvent.JoinVersion((ulong)version.Major, (ulong)version.Minor);
    }

    private static string ReadGamingRuntimeVersion()
    {
        try
        {
            XVersion version = Native.XSystemGetRuntimeInfo().RuntimeVersion;
            return version.Value == 0
                ? string.Empty
                : TelemetryEvent.JoinVersion(version.Major, version.Minor, version.Build, version.Revision);
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    private static unsafe string ReadXboxTitleId()
    {
        try
        {
            uint titleId = 0;
            return Native.XGameGetXboxTitleId(&titleId) >= 0 && titleId != 0
                ? titleId.ToString("X8", System.Globalization.CultureInfo.InvariantCulture)
                : string.Empty;
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }
}

// kernel32 only. The telemetry client and combase are never imported: see TelemetryTransport.
#if NET7_0_OR_GREATER

internal static partial class TelemetryNative
{
    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial void OutputDebugStringW(string message);
}

#else

internal static class TelemetryNative
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern void OutputDebugStringW(string message);
}

#endif
