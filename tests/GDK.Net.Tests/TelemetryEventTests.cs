using System;
using GDK.Net.Telemetry;
using Xunit;

namespace GDK.Net.Tests;

public sealed class TelemetryEventTests
{
    [Theory]
    [InlineData(true, (int)PackageIdentity.Unpackaged, true, true, (int)DevelopmentDecision.Suppressed)]
    [InlineData(false, (int)PackageIdentity.Packaged, true, true, (int)DevelopmentDecision.Packaged)]
    [InlineData(false, (int)PackageIdentity.Unknown, true, true, (int)DevelopmentDecision.Unavailable)]
    [InlineData(false, (int)PackageIdentity.Unpackaged, null, true, (int)DevelopmentDecision.Unavailable)]
    [InlineData(false, (int)PackageIdentity.Unpackaged, false, false, (int)DevelopmentDecision.Release)]
    [InlineData(false, (int)PackageIdentity.Unpackaged, true, false, (int)DevelopmentDecision.DevelopmentRuntime)]
    [InlineData(false, (int)PackageIdentity.Unpackaged, false, true, (int)DevelopmentDecision.DevelopmentRuntime)]
    public void ClassifiesDevelopmentEvidence(    bool suppressed, int packageValue, bool? debug, bool options,
            int expectedValue)
    {
        var package = (PackageIdentity)packageValue;
        var expected = (DevelopmentDecision)expectedValue;
        DevelopmentDecision decision = TelemetryEvent.Classify(new DevelopmentEvidence
        {
            Suppressed = suppressed,
            GamingPackage = package,
            DebugBuild = debug,
            InitializedWithOptions = options,
        });
        Assert.Equal(expected, decision);
        Assert.Equal(expected == DevelopmentDecision.DevelopmentRuntime, TelemetryEvent.IsEligible(decision));
    }

    [Theory]
    [InlineData(null, (int)EnvironmentSuppression.AbsentOrEmpty)]
    [InlineData("", (int)EnvironmentSuppression.AbsentOrEmpty)]
    [InlineData("0", (int)EnvironmentSuppression.Suppressed)]
    [InlineData("false", (int)EnvironmentSuppression.Suppressed)]
    public void AnyNonemptyValueSuppresses(string? value, int expectedValue)
    {
        string? requested = null;
        Assert.Equal((EnvironmentSuppression)expectedValue, TelemetryEvent.ProcessSuppression(name => { requested = name; return value; }));
        Assert.Equal("GDK_NET_SUPPRESS_TELEMETRY", requested);
    }

    [Fact]
    public void UnreadableEnvironmentIsUnavailable() =>
        Assert.Equal(EnvironmentSuppression.Unavailable,
            TelemetryEvent.ProcessSuppression(_ => throw new InvalidOperationException()));

    [Theory]
    [InlineData("1", true)]
    [InlineData("2604.4.0", true)]
    [InlineData("10.0.0.1", true)]
    [InlineData("12345678901234567890123456789012", true)]
    [InlineData("123456789012345678901234567890123", false)]
    [InlineData("1.2.3.4.5", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData(".1", false)]
    [InlineData("1.", false)]
    [InlineData("1..2", false)]
    [InlineData("1.0-preview", false)]
    [InlineData("v1", false)]
    public void ValidatesVersions(string? value, bool expected) =>
        Assert.Equal(expected, TelemetryEvent.IsValidVersion(value));

    [Fact]
    public void JoinsVersionComponents() =>
        Assert.Equal("10.0.26100.1", TelemetryEvent.JoinVersion(10, 0, 26100, 1));

    [Fact]
    public void SerializesExactPayloadWithoutTitleIds()
    {
        string? json = TelemetryEvent.ToJson(Metadata());
        Assert.Equal(
            "{\"name\":\"Microsoft.Gaming.GDKMiddleware.SdkComponentInitialized\",\"schemaVer\":\"1.0.0\"," +
            "\"componentId\":\"gdk_net\",\"componentVersion\":\"2604.4.0\",\"componentKind\":3," +
            "\"developmentContext\":3,\"engineName\":\".NET\",\"engineVersion\":\"10.0.1\"," +
            "\"gamingRuntimeVersion\":\"10.0.26100.1\",\"gdkBuildSdkVersion\":\"260404\"}",
            json);
        Assert.DoesNotContain("1234ABCD", json, StringComparison.Ordinal);
        Assert.DoesNotContain("AB12C", json, StringComparison.Ordinal);
    }

    [Fact]
    public void OmitsInvalidOptionalVersions()
    {
        string? json = TelemetryEvent.ToJson(Metadata(engineVersion: "10.0.1-preview", runtime: string.Empty));
        Assert.Equal(
            "{\"name\":\"Microsoft.Gaming.GDKMiddleware.SdkComponentInitialized\",\"schemaVer\":\"1.0.0\"," +
            "\"componentId\":\"gdk_net\",\"componentVersion\":\"2604.4.0\",\"componentKind\":3," +
            "\"developmentContext\":3,\"engineName\":\".NET\",\"gdkBuildSdkVersion\":\"260404\"}",
            json);
    }

    [Fact]
    public void EscapesStrings()
    {
        string? json = TelemetryEvent.ToJson(Metadata(componentId: "a\"b\\c\b\f\n\r\t\u0001\u001f"));
        Assert.Contains("\"componentId\":\"a\\\"b\\\\c\\b\\f\\n\\r\\t\\u0001\\u001f\"", json, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData((int)DevelopmentDecision.Release, "gdk_net")]
    [InlineData((int)DevelopmentDecision.Packaged, "gdk_net")]
    [InlineData((int)DevelopmentDecision.Suppressed, "gdk_net")]
    [InlineData((int)DevelopmentDecision.Unavailable, "gdk_net")]
    [InlineData((int)DevelopmentDecision.DevelopmentRuntime, "")]
    public void     IneligibleOrUnnamedEventHasNoPayload(int decision, string componentId) =>
            Assert.Null(TelemetryEvent.ToJson(Metadata(componentId: componentId, decision: (DevelopmentDecision)decision)));

    private static InitializationMetadata Metadata(
        string componentId = TelemetryEvent.GameRuntimeComponentId,
        DevelopmentDecision decision = DevelopmentDecision.DevelopmentRuntime,
        string engineVersion = "10.0.1",
        string runtime = "10.0.26100.1") => new()
        {
            ComponentId = componentId,
            ComponentVersion = "2604.4.0",
            Decision = decision,
            EngineVersion = engineVersion,
            GamingRuntimeVersion = runtime,
            GdkBuildSdkVersion = "260404",
            XboxTitleId = "1234ABCD",
            PlayFabTitleId = "AB12C",
        };

    [Fact]
    public void TitleIdSlotKeepsLastNonEmptyId()
    {
        var slot = new TitleIdSlot();
        Assert.Equal(string.Empty, slot.Value);

        slot.Note("AB12C");
        slot.Note(null);
        slot.Note(string.Empty);
        Assert.Equal("AB12C", slot.Value);

        slot.Note("DE34F");
        Assert.Equal("DE34F", slot.Value);
    }
}
