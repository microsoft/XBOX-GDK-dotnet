using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Xml.Linq;
using Xunit;

namespace GDK.Net.Tests;

public sealed class NuGetPackageTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "GdkNetPackageTests-" + Guid.NewGuid().ToString("N"));
    private static readonly string[] Frameworks = ["net8.0", "net10.0", "netstandard2.0"];
    private static readonly string[] OverrideFrameworks = ["net10.0", "netstandard2.0"];
    // MSBuild reads environment variables as properties, so a run with GdkNetTargetFrameworks set builds fewer frameworks.
    private static readonly string[] BuildFrameworks = Environment.GetEnvironmentVariable("GdkNetTargetFrameworks") is { Length: > 0 } filter
        ? Frameworks.Where(tfm => filter.Split(';', ',').Select(s => s.Trim()).Contains(tfm)).ToArray()
        : Frameworks;
    private const string FixtureVersion = "2604.4.0-ci.123";
    private static readonly string[] TelemetryFiles =
        ["Microsoft.Xbox.Telemetry.dll", "msvcp140_app.dll", "vcruntime140_app.dll", "vcruntime140_1_app.dll"];

    public NuGetPackageTests() => Directory.CreateDirectory(_directory);

    [Fact]
    public async Task ValidOfflineFixtureProducesEvidence()
    {
        string package = CreateFixture();
        string report = Path.Combine(_directory, "evidence", "report.json");
        var result = await RunScript("verify-package.ps1", "-PackagePath", package,
            "-ExpectedVersion", FixtureVersion, "-ReportPath", report);
        Assert.True(result.ExitCode == 0, result.Output);
        using JsonDocument json = JsonDocument.Parse(File.ReadAllText(report));
        Assert.True(json.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal("GDK.Net", json.RootElement.GetProperty("packageId").GetString());
        Assert.Equal(FixtureVersion, json.RootElement.GetProperty("version").GetString());
        Assert.False(json.RootElement.GetProperty("gdkRedistTargetsIncluded").GetBoolean());
        Assert.Equal(Frameworks, json.RootElement.GetProperty("targetFrameworks").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal("off", json.RootElement.GetProperty("telemetryMode").GetString());
    }

    [Fact]
    public async Task OverrideFixtureVerifiesOnlyExpectedFrameworks()
    {
        string package = CreateFixture(frameworks: OverrideFrameworks);
        string report = Path.Combine(_directory, "override.json");
        var result = await RunScript("verify-package.ps1", "-PackagePath", package,
            "-ExpectedVersion", FixtureVersion, "-ReportPath", report, "-TargetFrameworks", "net10.0,netstandard2.0");
        Assert.True(result.ExitCode == 0, result.Output);
        using JsonDocument json = JsonDocument.Parse(File.ReadAllText(report));
        Assert.Equal(OverrideFrameworks, json.RootElement.GetProperty("targetFrameworks").EnumerateArray().Select(e => e.GetString()));

        var fullSet = await RunScript("verify-package.ps1", "-PackagePath", package, "-ExpectedVersion", FixtureVersion);
        Assert.NotEqual(0, fullSet.ExitCode);
        Assert.Contains("lib/net8.0/GDK.Net.dll", fullSet.Output);
    }

    [Fact]
    public async Task OverrideRejectsUnexpectedFrameworkFolder()
    {
        string package = CreateFixture();
        string report = Path.Combine(_directory, "unexpected.json");
        var result = await RunScript("verify-package.ps1", "-PackagePath", package,
            "-ExpectedVersion", FixtureVersion, "-ReportPath", report, "-TargetFrameworks", "net10.0,netstandard2.0");
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Unexpected lib folder 'lib/net8.0/'", result.Output);
        using JsonDocument json = JsonDocument.Parse(File.ReadAllText(report));
        Assert.False(json.RootElement.GetProperty("success").GetBoolean());
    }

    [Fact]
    public async Task PackageVerifierAcceptsCaseInsensitiveExpectedTelemetrySettings()
    {
        bool telemetryEnabled = ReadTelemetryBuildSetting("GdkNetTelemetry");
        bool telemetryUploadEnabled = ReadTelemetryBuildSetting("GdkNetTelemetryUpload");
        string mode = telemetryEnabled ? "upload" : "off";
        string package = CreateFixture(telemetryEnabled ? "telemetry" : null);
        string report = Path.Combine(_directory, "uppercase-settings.json");
        var result = await RunScript("verify-package.ps1", "-PackagePath", package,
            "-ExpectedVersion", FixtureVersion, "-ReportPath", report,
            "-TelemetryMode", mode,
            "-ExpectedGdkNetTelemetry", telemetryEnabled.ToString().ToUpperInvariant(),
            "-ExpectedGdkNetTelemetryUpload", telemetryUploadEnabled.ToString().ToUpperInvariant());
        Assert.True(result.ExitCode == 0, result.Output);
        using JsonDocument json = JsonDocument.Parse(File.ReadAllText(report));
        Assert.Equal(mode, json.RootElement.GetProperty("telemetryMode").GetString());
        Assert.Equal(telemetryEnabled.ToString().ToLowerInvariant(),
            json.RootElement.GetProperty("gdkNetTelemetry").GetString());
        Assert.Equal(telemetryUploadEnabled.ToString().ToLowerInvariant(),
            json.RootElement.GetProperty("gdkNetTelemetryUpload").GetString());
    }

    [Theory]
    [InlineData("upload")]
    [InlineData("Upload")]
    public async Task UploadModeAcceptsTelemetryClientFiles(string telemetryMode)
    {
        string package = CreateFixture("telemetry");
        string report = Path.Combine(_directory, "upload.json");
        var result = await RunScript("verify-package.ps1", "-PackagePath", package,
            "-ExpectedVersion", FixtureVersion, "-ReportPath", report, "-TelemetryMode", telemetryMode);
        Assert.True(result.ExitCode == 0, result.Output);
        using JsonDocument json = JsonDocument.Parse(File.ReadAllText(report));
        Assert.True(json.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal("upload", json.RootElement.GetProperty("telemetryMode").GetString());
    }

    [Theory]
    [InlineData("telemetry", "off", "Telemetry client file")]
    [InlineData("telemetry-forwarder", "off", "vcruntime140_app.dll")]
    [InlineData("telemetry-missing", "upload", "runtimes/win-x64/native/vcruntime140_1_app.dll")]
    [InlineData("telemetry-elsewhere", "upload", "lib/net8.0/Microsoft.Xbox.Telemetry.dll")]
    [InlineData("native-folder", "upload", "runtimes/win-x64/native/data.bin")]
    public async Task TelemetryModeRejectsWrongClientFiles(string defect, string mode, string expectedError)
    {
        string package = CreateFixture(defect);
        string report = Path.Combine(_directory, "telemetry-failure.json");
        var result = await RunScript("verify-package.ps1", "-PackagePath", package,
            "-ExpectedVersion", FixtureVersion, "-ReportPath", report, "-TelemetryMode", mode);
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(expectedError, result.Output, StringComparison.OrdinalIgnoreCase);
        using JsonDocument json = JsonDocument.Parse(File.ReadAllText(report));
        Assert.False(json.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal(mode, json.RootElement.GetProperty("telemetryMode").GetString());
    }

    [Theory]
    [InlineData("GdkNetTelemetryUpload=true", "GdkNetTelemetryUpload=true requires GdkNetTelemetry=true")]
    [InlineData("GdkNetTelemetry=maybe", "GdkNetTelemetry must be 'true' or 'false', not 'maybe'")]
    [InlineData("GdkNetTelemetry=true", "Microsoft.Xbox.Telemetry.dll")]
    public async Task TelemetryBuildSwitchesFailClearly(string property, string expectedError)
    {
        var result = await Run("dotnet", "msbuild", Path.Combine(RepositoryRoot(), "src", "GDK.Net", "GDK.Net.csproj"),
            "-nologo", "-t:GdkNetValidateTelemetry", "-p:" + property,
            "-p:GdkNetXboxTelemetryDir=" + Path.Combine(_directory, "no-packages"));
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(expectedError, result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TelemetryBuildSwitchesAcceptCompletePackageDirectory()
    {
        string root = Path.Combine(_directory, "packages");
        foreach (string file in TelemetryPackageFiles(root))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(file, [1]);
        }
        var result = await Run("dotnet", "msbuild", Path.Combine(RepositoryRoot(), "src", "GDK.Net", "GDK.Net.csproj"),
            "-nologo", "-t:GdkNetValidateTelemetry", "-p:GdkNetTelemetry=true", "-p:GdkNetTelemetryUpload=true",
            "-p:GdkNetXboxTelemetryDir=" + root);
        Assert.True(result.ExitCode == 0, result.Output);
    }

    [Theory]
    [InlineData("version", "Expected version")]
    [InlineData("id", "Expected package ID")]
    [InlineData("dll", "lib/net8.0/GDK.Net.dll")]
    [InlineData("xml", "lib/net10.0/GDK.Net.xml")]
    [InlineData("wrong-xml", "XML documentation for GDK.Net")]
    [InlineData("symbols", "Missing matching symbol package")]
    [InlineData("pdb", "lib/netstandard2.0/GDK.Net.pdb")]
    [InlineData("bad-pdb", "portable PDB")]
    [InlineData("wrong-pdb", "does not match the managed assembly")]
    [InlineData("symbol-version", "Symbol package ID/version")]
    [InlineData("license", "MIT license")]
    [InlineData("readme", "README.md")]
    [InlineData("repository", "repository URL")]
    [InlineData("edition", "GdkEdition")]
    [InlineData("native-masquerade", "managed IL assembly")]
    [InlineData("native", "other.dll")]
    [InlineData("gdk", "xgameruntime.thunks.dll")]
    [InlineData("playfab", "Party.dll")]
    [InlineData("native-folder", "runtimes/win-x64/native/data.bin")]
    [InlineData("redist-targets", "GdkRedist.targets")]
    [InlineData("symbol-native", "PlayFabCore.dll")]
    [InlineData("duplicate", "Duplicate package entry")]
    public async Task InvalidOfflineFixtureFailsWithEvidence(string defect, string expectedError)
    {
        string package = CreateFixture(defect);
        string report = Path.Combine(_directory, "failure.json");
        var result = await RunScript("verify-package.ps1", "-PackagePath", package,
            "-ExpectedVersion", FixtureVersion, "-ReportPath", report);
        Assert.NotEqual(0, result.ExitCode);
        Assert.True(result.Output.Contains(expectedError, StringComparison.OrdinalIgnoreCase), result.Output);
        using JsonDocument json = JsonDocument.Parse(File.ReadAllText(report));
        Assert.False(json.RootElement.GetProperty("success").GetBoolean());
        Assert.NotEmpty(json.RootElement.GetProperty("errors").EnumerateArray());
        Assert.Equal(defect == "redist-targets", json.RootElement.GetProperty("gdkRedistTargetsIncluded").GetBoolean());
    }

    [Fact]
    public async Task MissingPackageFailsWithEvidence()
    {
        string report = Path.Combine(_directory, "missing.json");
        var result = await RunScript("verify-package.ps1", "-PackagePath",
            Path.Combine(_directory, "missing.nupkg"), "-ReportPath", report);
        Assert.NotEqual(0, result.ExitCode);
        using JsonDocument json = JsonDocument.Parse(File.ReadAllText(report));
        Assert.False(json.RootElement.GetProperty("success").GetBoolean());
    }

    [Fact]
    public async Task PackAndVerifyRealPackageThenOverrideCiVersionWithoutBuild()
    {
        string[] originalArtifacts = SnapshotLibraryArtifacts();
        string output = Path.Combine(_directory, "real packages");
        var pack = await RunScript("pack.ps1", "-OutputDirectory", output);
        Assert.True(pack.ExitCode == 0, pack.Output);
        string version = XDocument.Load(Path.Combine(RepositoryRoot(), "Directory.Build.props"))
            .Descendants("VersionPrefix").Single().Value;
        string package = Path.Combine(output, $"GDK.Net.{version}.nupkg");
        Assert.True(File.Exists(package), pack.Output);
        Assert.True(File.Exists(Path.ChangeExtension(package, ".snupkg")), pack.Output);
        var verify = await RunScript("verify-package.ps1", "-PackagePath", package, "-ExpectedVersion", version,
            "-TargetFrameworks", string.Join(",", BuildFrameworks));
        Assert.True(verify.ExitCode == 0, verify.Output);
        Assert.Equal(BuildFrameworks.Order(StringComparer.Ordinal), LibFolders(package));
        using (ZipArchive archive = ZipFile.OpenRead(package))
        {
            Assert.DoesNotContain(archive.Entries, entry => entry.FullName.EndsWith("GdkRedist.targets", StringComparison.OrdinalIgnoreCase));
        }

        string[] buildFiles = BuildFrameworks.SelectMany(tfm => new[] { "GDK.Net.dll", "GDK.Net.pdb" }
            .Select(name => Path.Combine(_directory, "artifacts", "bin", "GDK.Net", $"release_{tfm}", name))).ToArray();
        DateTime[] writeTimes = buildFiles.Select(File.GetLastWriteTimeUtc).ToArray();
        byte[][] contents = buildFiles.Select(File.ReadAllBytes).ToArray();
        var ciPack = await RunScript("pack.ps1", "-Configuration", "Release",
            "-Version", FixtureVersion, "-OutputDirectory", output, "-NoBuild");
        Assert.True(ciPack.ExitCode == 0, ciPack.Output);
        string ciPackage = Path.Combine(output, $"GDK.Net.{FixtureVersion}.nupkg");
        Assert.True(File.Exists(ciPackage), ciPack.Output);
        Assert.True(File.Exists(Path.ChangeExtension(ciPackage, ".snupkg")), ciPack.Output);
        var ciVerify = await RunScript("verify-package.ps1", "-PackagePath", ciPackage, "-ExpectedVersion", FixtureVersion,
            "-TargetFrameworks", string.Join(",", BuildFrameworks));
        Assert.True(ciVerify.ExitCode == 0, ciVerify.Output);
        for (int i = 0; i < buildFiles.Length; i++)
        {
            Assert.Equal(writeTimes[i], File.GetLastWriteTimeUtc(buildFiles[i]));
            Assert.Equal(contents[i], File.ReadAllBytes(buildFiles[i]));
        }

        string telemetryRoot = Path.Combine(_directory, "telemetry-packages");
        foreach (string file in TelemetryPackageFiles(telemetryRoot))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(file, [1]);
        }
        const string mismatchedVersion = "2604.4.0-no-build-mismatch";
        var mismatchedPack = await RunScript("pack.ps1", "-Configuration", "Release",
            "-Version", mismatchedVersion, "-OutputDirectory", output, "-NoBuild",
            "-Telemetry", "-TelemetryUpload", "-XboxTelemetryDir", telemetryRoot);
        Assert.NotEqual(0, mismatchedPack.ExitCode);
        Assert.Contains($"GdkNetTelemetry in 'lib/{BuildFrameworks[0]}/GDK.Net.dll' is 'false'; expected 'true'",
            mismatchedPack.Output, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(output, $"GDK.Net.{mismatchedVersion}.nupkg")));
        Assert.Equal(originalArtifacts, SnapshotLibraryArtifacts());
    }

    [Fact]
    public async Task PackWithFrameworkOverrideShipsOnlyThoseFrameworks()
    {
        string[] originalArtifacts = SnapshotLibraryArtifacts();
        string output = Path.Combine(_directory, "override packages");
        var pack = await RunScript("pack.ps1", "-OutputDirectory", output, "-TargetFrameworks", "net10.0,netstandard2.0");
        Assert.True(pack.ExitCode == 0, pack.Output);
        string package = Directory.GetFiles(output, "*.nupkg").Single();
        Assert.Equal(OverrideFrameworks, LibFolders(package));
        Assert.Equal(OverrideFrameworks, LibFolders(Path.ChangeExtension(package, ".snupkg")));
        using JsonDocument assets = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(_directory, "artifacts", "obj", "GDK.Net", "project.assets.json")));
        Assert.Equal(OverrideFrameworks, assets.RootElement.GetProperty("targets").EnumerateObject()
            .Select(target => target.Name.Split('/')[0]).Order(StringComparer.Ordinal));
        Assert.Equal(originalArtifacts, SnapshotLibraryArtifacts());
    }

    [Fact]
    public async Task PackFailsWhenNoBuildConfigurationHasNoArtifacts()
    {
        var result = await RunScript("pack.ps1", "-Configuration", "Missing-" + Guid.NewGuid().ToString("N"),
            "-OutputDirectory", _directory, "-NoBuild");
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("dotnet pack failed", result.Output);
        Assert.Empty(Directory.GetFiles(_directory, "*.nupkg"));
        Assert.Empty(Directory.GetDirectories(_directory, ".pack-*"));
    }

    [Theory]
    [InlineData(";")]
    [InlineData(" , ")]
    public async Task PackRejectsEmptyFrameworkOverride(string frameworks)
    {
        var result = await RunScript("pack.ps1", "-OutputDirectory", _directory, "-NoBuild", "-TargetFrameworks", frameworks);
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("TargetFrameworks must name at least one framework", result.Output);
        Assert.Empty(Directory.GetFiles(_directory, "*.nupkg"));
    }

    private static string[] LibFolders(string archivePath)
    {
        using ZipArchive archive = ZipFile.OpenRead(archivePath);
        return archive.Entries.Where(entry => entry.FullName.StartsWith("lib/", StringComparison.Ordinal))
            .Select(entry => entry.FullName.Split('/')[1]).Distinct().Order(StringComparer.Ordinal).ToArray();
    }

    private string CreateFixture(string? defect = null, string[]? frameworks = null)
    {
        frameworks ??= Frameworks;
        string package = Path.Combine(_directory, $"GDK.Net.{FixtureVersion}.nupkg");
        string symbols = Path.ChangeExtension(package, ".snupkg");
        byte[] assembly = File.ReadAllBytes(typeof(GameRuntime).Assembly.Location);
        byte[] pdb = File.ReadAllBytes(Path.ChangeExtension(typeof(GameRuntime).Assembly.Location, ".pdb"));
        using (ZipArchive archive = ZipFile.Open(package, ZipArchiveMode.Create))
        {
            AddText(archive, "GDK.Net.nuspec", Nuspec(
                defect == "version" ? "2604.4.0" : FixtureVersion, defect));
            if (defect != "readme") AddText(archive, "README.md", "# GDK.Net");
            foreach (string tfm in frameworks)
            {
                if (defect != "dll" || tfm != "net8.0")
                {
                    byte[] bytes = defect == "native-masquerade" ? NativePe() : assembly;
                    if (defect == "edition")
                    {
                        bytes = Encoding.Latin1.GetBytes(Encoding.Latin1.GetString(assembly)
                            .Replace(ReadEdition(), "999999", StringComparison.Ordinal));
                    }
                    AddBytes(archive, $"lib/{tfm}/GDK.Net.dll", bytes);
                }
                if (defect != "xml" || tfm != "net10.0")
                    AddText(archive, $"lib/{tfm}/GDK.Net.xml", defect == "wrong-xml" ? "<other/>" :
                        "<doc><assembly><name>GDK.Net</name></assembly></doc>");
            }
            if (defect == "native") AddBytes(archive, "lib/net8.0/other.dll", [1]);
            if (defect == "gdk") AddBytes(archive, "xgameruntime.thunks.dll", [1]);
            if (defect == "playfab") AddBytes(archive, "tools/Party.dll", [1]);
            if (defect == "native-folder") AddBytes(archive, "runtimes/win-x64/native/data.bin", [1]);
            if (defect == "redist-targets") AddText(archive, "build/GdkRedist.targets", "<Project/>");
            if (defect == "duplicate") AddBytes(archive, "lib/net8.0/GDK.Net.dll", assembly);
            if (defect is "telemetry" or "telemetry-missing")
            {
                foreach (string name in TelemetryFiles.Where(name => defect == "telemetry" || name != "vcruntime140_1_app.dll"))
                    AddBytes(archive, $"runtimes/win-x64/native/{name}", [1]);
            }
            if (defect == "telemetry-forwarder") AddBytes(archive, "runtimes/win-x64/native/vcruntime140_app.dll", [1]);
            if (defect == "telemetry-elsewhere")
            {
                foreach (string name in TelemetryFiles)
                    AddBytes(archive, $"runtimes/win-x64/native/{name}", [1]);
                AddBytes(archive, "lib/net8.0/Microsoft.Xbox.Telemetry.dll", [1]);
            }
        }
        if (defect != "symbols")
        {
            using ZipArchive archive = ZipFile.Open(symbols, ZipArchiveMode.Create);
            AddText(archive, "GDK.Net.nuspec", Nuspec(defect == "symbol-version" ? "2604.4.0" : FixtureVersion));
            foreach (string tfm in frameworks)
            {
                if (defect != "pdb" || tfm != "netstandard2.0")
                {
                    byte[] bytes = defect == "bad-pdb" ? [1] : pdb;
                    if (defect == "wrong-pdb")
                        bytes = File.ReadAllBytes(Path.ChangeExtension(typeof(NuGetPackageTests).Assembly.Location, ".pdb"));
                    AddBytes(archive, $"lib/{tfm}/GDK.Net.pdb", bytes);
                }
            }
            if (defect == "symbol-native") AddBytes(archive, "PlayFabCore.dll", [1]);
        }
        return package;
    }

    private static byte[] NativePe()
    {
        // A PE image without a CLR header must fail even at the required managed DLL path.
        byte[] image = File.ReadAllBytes(typeof(GameRuntime).Assembly.Location);
        int peOffset = BitConverter.ToInt32(image, 0x3c);
        int optionalHeader = peOffset + 24;
        int directories = optionalHeader + (BitConverter.ToUInt16(image, optionalHeader) == 0x20b ? 112 : 96);
        Array.Clear(image, directories + 14 * 8, 8);
        return image;
    }

    private static string Nuspec(string version, string? defect = null) =>
        new XElement("package", new XElement("metadata",
            new XElement("id", defect == "id" ? "Other" : "GDK.Net"),
            new XElement("version", version),
            new XElement("license", new XAttribute("type", "expression"), defect == "license" ? "Other" : "MIT"),
            new XElement("readme", "README.md"),
            new XElement("repository", new XAttribute("type", "git"),
                new XAttribute("url", defect == "repository" ? "https://example.com/other" : "https://github.com/microsoft/XBOX-GDK-dotnet"),
                new XAttribute("commit", new string('a', 40))))).ToString();

    private static string ReadEdition()
    {
        using JsonDocument metadata = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(RepositoryRoot(), ".github", "gdk-version.json")));
        return metadata.RootElement.GetProperty("edition").GetString()!;
    }

    private static void AddText(ZipArchive archive, string name, string text) =>
        AddBytes(archive, name, Encoding.UTF8.GetBytes(text));

    private static void AddBytes(ZipArchive archive, string name, byte[] bytes)
    {
        using Stream stream = archive.CreateEntry(name).Open();
        stream.Write(bytes);
    }

    private static string[] TelemetryPackageFiles(string root) =>
    [
        Path.Combine(root, "Microsoft.Xbox.Telemetry", "build", "native", "lib", "x64", "Microsoft.Xbox.Telemetry.dll"),
        .. TelemetryFiles.Skip(1).Select(name => Path.Combine(root, "Microsoft.VCRTForwarders.140", "runtimes",
            "win10-x64", "native", "release", name)),
    ];

    private static bool ReadTelemetryBuildSetting(string name)
    {
        AssemblyMetadataAttribute metadata = typeof(GameRuntime).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(attribute => attribute.Key == name);
        return bool.TryParse(metadata.Value, out bool value)
            ? value
            : throw new InvalidOperationException($"Assembly metadata '{name}' is not a Boolean value.");
    }

    private static string[] SnapshotLibraryArtifacts() =>
        new[] { "bin", "obj" }
            .Select(name => Path.Combine(RepositoryRoot(), "src", "GDK.Net", name))
            .Where(Directory.Exists)
            .SelectMany(directory => Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            .Order(StringComparer.Ordinal)
            .Select(path => $"{path}:{File.GetLastWriteTimeUtc(path).Ticks}:{Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))}")
            .ToArray();

    private Task<(int ExitCode, string Output)> RunScript(string script, params string[] arguments) =>
        Run("pwsh", new[] { "-NoLogo", "-NoProfile", "-File", Path.Combine(RepositoryRoot(), "eng", script) }
            .Concat(arguments).ToArray());

    private async Task<(int ExitCode, string Output)> Run(string fileName, params string[] arguments)
    {
        string command = fileName == "pwsh" ? Path.GetFileName(arguments[3]) : $"{fileName} {arguments[0]}";
        var start = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = RepositoryRoot(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);
        start.Environment.Remove("GameDKCoreLatest");
        start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        start.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        start.Environment["UseSharedCompilation"] = "false";
        if (command == "pack.ps1")
        {
            start.Environment["UseArtifactsOutput"] = "true";
            start.Environment["ArtifactsPath"] = Path.Combine(_directory, "artifacts");
        }
        using Process process = Process.Start(start)!;
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromMinutes(4));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            await Task.WhenAll(stdout, stderr).WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
            throw new TimeoutException($"{command} did not finish and close its output streams in four minutes.");
        }
        return (process.ExitCode, await stdout + Environment.NewLine + await stderr);
    }

    private static string RepositoryRoot()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "GDK.Net.slnx")))
            root = root.Parent;
        return root?.FullName ?? throw new DirectoryNotFoundException("Cannot find GDK.Net.slnx.");
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
