// Pure initialization-telemetry logic: development eligibility, process suppression, and the
// Microsoft.Gaming.GDKMiddleware.SdkComponentInitialized 1.0.0 payload. It has no native or
// build-generated dependency, so GDK.Net.Tests compiles this file directly when the library is
// built without telemetry. See docs/initialization-telemetry.md.

using System;
using System.Globalization;
using System.Text;

namespace GDK.Net.Telemetry;

// Local evidence and decisions only; these are not wire values.
internal enum PackageIdentity
{
    Unknown,
    Unpackaged,
    Packaged,
}

internal enum DevelopmentDecision
{
    Suppressed,
    Packaged,
    Unavailable,
    Release,
    DevelopmentRuntime,
}

internal enum EnvironmentSuppression
{
    AbsentOrEmpty,
    Suppressed,
    Unavailable,
}

internal readonly struct DevelopmentEvidence
{
    public bool Suppressed { get; init; }

    public PackageIdentity GamingPackage { get; init; }

    /// <summary>
    /// Whether the entry assembly was built without JIT optimization (a Debug build), or
    /// <see langword="null"/> when that cannot be read.
    /// </summary>
    public bool? DebugBuild { get; init; }

    public bool InitializedWithOptions { get; init; }
}

internal sealed class InitializationMetadata
{
    public string ComponentId { get; init; } = string.Empty;

    public string ComponentVersion { get; init; } = string.Empty;

    public DevelopmentDecision Decision { get; init; } = DevelopmentDecision.Unavailable;

    public string EngineVersion { get; init; } = string.Empty;

    public string GamingRuntimeVersion { get; init; } = string.Empty;

    public string GdkBuildSdkVersion { get; init; } = string.Empty;

    // Collected locally only. The SdkComponentInitialized 1.0.0 schema has no title fields, so
    // they are never serialized.
    public string XboxTitleId { get; init; } = string.Empty;

    public string PlayFabTitleId { get; init; } = string.Empty;
}

/// <summary>
/// The last title ID the title gave to a successful PlayFab call. Read when an event is built, so
/// an ID given after that event is absent from it. Local evidence only: never serialized.
/// </summary>
internal sealed class TitleIdSlot
{
    private string _value = string.Empty;

    public string Value => System.Threading.Volatile.Read(ref _value);

    public void Note(string? titleId)
    {
        if (!string.IsNullOrEmpty(titleId))
        {
            System.Threading.Volatile.Write(ref _value, titleId!);
        }
    }
}

internal static class TelemetryEvent
{
    internal const string SuppressionVariable = "GDK_NET_SUPPRESS_TELEMETRY";
    internal const string GameRuntimeComponentId = "gdk_net";
    internal const string PlayFabComponentId = "gdk_net_playfab";

    private const int VersionLimit = 32;
    private const int VersionComponentLimit = 4;

    // SdkComponentInitialized 1.0.0 int32 enum values.
    private const int ComponentKindEngineAddon = 3;
    private const int DevelopmentContextOtherRuntime = 3;

    internal static DevelopmentDecision Classify(DevelopmentEvidence evidence)
    {
        if (evidence.Suppressed)
        {
            return DevelopmentDecision.Suppressed;
        }

        if (evidence.GamingPackage == PackageIdentity.Packaged)
        {
            return DevelopmentDecision.Packaged;
        }

        if (evidence.GamingPackage != PackageIdentity.Unpackaged || evidence.DebugBuild is null)
        {
            return DevelopmentDecision.Unavailable;
        }

        return evidence.DebugBuild.Value || evidence.InitializedWithOptions
            ? DevelopmentDecision.DevelopmentRuntime
            : DevelopmentDecision.Release;
    }

    internal static bool IsEligible(DevelopmentDecision decision) =>
        decision == DevelopmentDecision.DevelopmentRuntime;

    /// <summary>
    /// Any nonempty value (including <c>0</c> and <c>false</c>) suppresses. An environment that
    /// cannot be read reports <see cref="EnvironmentSuppression.Unavailable"/>, which callers
    /// treat as suppressed.
    /// </summary>
    internal static EnvironmentSuppression ProcessSuppression(Func<string, string?> read)
    {
        try
        {
            return string.IsNullOrEmpty(read(SuppressionVariable))
                ? EnvironmentSuppression.AbsentOrEmpty
                : EnvironmentSuppression.Suppressed;
        }
        catch (Exception)
        {
            return EnvironmentSuppression.Unavailable;
        }
    }

    internal static EnvironmentSuppression ProcessSuppression() =>
        ProcessSuppression(Environment.GetEnvironmentVariable);

    /// <summary>One to four dot-separated decimal components, at most 32 characters.</summary>
    internal static bool IsValidVersion(string? value)
    {
        if (value is null || value.Length == 0 || value.Length > VersionLimit)
        {
            return false;
        }

        int components = 1;
        bool digitSeen = false;
        foreach (char c in value)
        {
            if (c is >= '0' and <= '9')
            {
                digitSeen = true;
            }
            else if (c == '.' && digitSeen && components < VersionComponentLimit)
            {
                components++;
                digitSeen = false;
            }
            else
            {
                return false;
            }
        }

        return digitSeen;
    }

    internal static string JoinVersion(params ulong[] components)
    {
        var builder = new StringBuilder();
        foreach (ulong component in components)
        {
            if (builder.Length != 0)
            {
                builder.Append('.');
            }

            builder.Append(component.ToString(CultureInfo.InvariantCulture));
        }

        return builder.ToString();
    }

    /// <summary>
    /// Serializes the SdkComponentInitialized 1.0.0 payload. Returns <see langword="null"/> for an
    /// ineligible decision or an empty component ID; malformed optional versions are omitted.
    /// </summary>
    internal static string? ToJson(InitializationMetadata metadata)
    {
        if (!IsEligible(metadata.Decision) || string.IsNullOrEmpty(metadata.ComponentId))
        {
            return null;
        }

        var json = new StringBuilder("{\"name\":\"Microsoft.Gaming.GDKMiddleware.SdkComponentInitialized\"");
        AppendField(json, "schemaVer", "1.0.0");
        AppendField(json, "componentId", metadata.ComponentId);
        AppendVersion(json, "componentVersion", metadata.ComponentVersion);
        AppendField(json, "componentKind", ComponentKindEngineAddon);
        AppendField(json, "developmentContext", DevelopmentContextOtherRuntime);
        AppendField(json, "engineName", ".NET");
        AppendVersion(json, "engineVersion", metadata.EngineVersion);
        AppendVersion(json, "gamingRuntimeVersion", metadata.GamingRuntimeVersion);
        AppendVersion(json, "gdkBuildSdkVersion", metadata.GdkBuildSdkVersion);
        json.Append('}');
        return json.ToString();
    }

    private static void AppendString(StringBuilder json, string value)
    {
        const string hex = "0123456789abcdef";
        json.Append('"');
        foreach (char c in value)
        {
            switch (c)
            {
                case '"': json.Append("\\\""); break;
                case '\\': json.Append("\\\\"); break;
                case '\b': json.Append("\\b"); break;
                case '\f': json.Append("\\f"); break;
                case '\n': json.Append("\\n"); break;
                case '\r': json.Append("\\r"); break;
                case '\t': json.Append("\\t"); break;
                default:
                    if (c < 0x20)
                    {
                        json.Append("\\u00").Append(hex[c >> 4]).Append(hex[c & 0x0F]);
                    }
                    else
                    {
                        json.Append(c);
                    }

                    break;
            }
        }

        json.Append('"');
    }

    private static void AppendField(StringBuilder json, string name, string value)
    {
        json.Append(",\"").Append(name).Append("\":");
        AppendString(json, value);
    }

    private static void AppendField(StringBuilder json, string name, int value) =>
        json.Append(",\"").Append(name).Append("\":").Append(value.ToString(CultureInfo.InvariantCulture));

    private static void AppendVersion(StringBuilder json, string name, string value)
    {
        if (IsValidVersion(value))
        {
            AppendField(json, name, value);
        }
    }
}
