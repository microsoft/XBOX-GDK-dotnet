using System;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Xml.Linq;
using Xunit;

namespace GDK.Net.Tests;

public class VersionMetadataTests
{
    [Fact]
    public void BuildPropertiesAndGdkMetadataAgree()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "GDK.Net.slnx")))
        {
            root = root.Parent;
        }

        Assert.NotNull(root);
        XElement properties = XDocument.Load(Path.Combine(root.FullName, "Directory.Build.props")).Root!;
        string edition = Assert.Single(properties.Descendants("GdkEdition")).Value;
        string versionPrefix = Assert.Single(properties.Descendants("VersionPrefix")).Value;
        using JsonDocument metadata = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(root.FullName, ".github", "gdk-version.json")));
        string family = metadata.RootElement.GetProperty("family").GetString()!;
        string jsonEdition = metadata.RootElement.GetProperty("edition").GetString()!;

        Assert.Matches("^[0-9]{4}$", family);
        Assert.Matches("^[0-9]{6}$", jsonEdition);
        Assert.Equal(edition, jsonEdition);
        Assert.Equal(family, edition[..4]);

        Version version = Version.Parse(versionPrefix);
        Assert.Equal(int.Parse(family, CultureInfo.InvariantCulture), version.Major);
        Assert.Equal(int.Parse(edition[4..], CultureInfo.InvariantCulture), version.Minor);
        Assert.True(version.Build >= 0, "VersionPrefix must include a project patch number.");
        Assert.Equal(-1, version.Revision);

        string? assemblyEdition = Assert.Single(
            typeof(GameRuntime).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>(),
            attribute => attribute.Key == "GdkEdition").Value;
        Assert.Equal(edition, assemblyEdition);
    }
}
