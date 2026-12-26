using System.Runtime.CompilerServices;
using System.Xml.Linq;

namespace Openza.Tasks.Tests;

public sealed class WindowsMsixManifestTests
{
    [Fact]
    public void Production_publish_stamps_runtime_versions_from_manifest_without_changing_Dev()
    {
        var root = RepositoryRoot();
        var script = File.ReadAllText(Path.Combine(root, "scripts/windows/package-msix.ps1"));
        var production = script[script.IndexOf("if ($Channel -ceq 'Production')", StringComparison.Ordinal)..
            script.IndexOf("& dotnet publish", StringComparison.Ordinal)];
        Assert.Contains("packaging/windows/Package.Production.appxmanifest", production);
        Assert.Contains("[Version]$productionManifest.Package.Identity.Version", production);
        Assert.Contains("$packageVersion.ToString(3)", production);
        foreach (var property in new[] { "Version", "InformationalVersion" })
            Assert.Contains($"-p:{property}=$productVersion", production);
        foreach (var property in new[] { "AssemblyVersion", "FileVersion" })
            Assert.Contains($"-p:{property}=$packageVersion", production);
        Assert.Contains("-p:IncludeSourceRevisionInInformationalVersion=false", production);
        Assert.Contains("$profile = @()", script[..script.IndexOf("if ($Channel -ceq 'Production')", StringComparison.Ordinal)]);
    }

    [Fact]
    public void Msix_publish_includes_the_cli_payload_and_channel_package_profile()
    {
        var root = RepositoryRoot();
        var script = File.ReadAllText(Path.Combine(root, "scripts/windows/package-msix.ps1"));
        Assert.Contains("src/Openza.Tasks.Cli/Openza.Tasks.Cli.csproj", script);
        Assert.Contains("src/Openza.Tasks.Cli/Openza.Tasks.Cli.Package.csproj", script);
        Assert.Contains("$cliLayout = Join-Path $build 'cli'", script);
        Assert.Contains("publish different copies", script);
        Assert.Contains("CLI publish failed", script);
        foreach (var file in new[] { "openza.exe", "openza.dll", "openza.deps.json", "openza.runtimeconfig.json" })
            Assert.Contains($"'{file}'", script);
    }

    [Fact]
    public void Production_package_version_is_store_valid_and_exceeds_previous_Production_package()
    {
        var root = RepositoryRoot();
        XNamespace ns = "http://schemas.microsoft.com/appx/manifest/foundation/windows10";
        var manifest = XDocument.Load(Path.Combine(root, "packaging/windows/Package.Production.appxmanifest"));
        var versionText = (string)manifest.Root!.Element(ns + "Identity")!.Attribute("Version")!;
        var components = versionText.Split('.');

        Assert.Equal(4, components.Length);
        Assert.All(components, component => Assert.True(ushort.TryParse(component, out _)));
        Assert.Equal("2.0.0.0", versionText);
        Assert.True(Version.Parse(versionText) > new Version(1, 8, 1, 0));
        Assert.Equal(0, Version.Parse(versionText).Revision);
    }

    private static string RepositoryRoot([CallerFilePath] string source = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "../.."));

    [Theory]
    [InlineData("Dev", "Package.Dev.appxmanifest", "0.1.3.0")]
    [InlineData("Production", "Package.appxmanifest", "2.0.0.0")]
    public void Manifest_preserves_WinUI_identity_and_increases_version(string channel, string baselineFile, string version)
    {
        var root = RepositoryRoot();
        var baseline = XDocument.Load(Path.Combine(root, "src/Openza.Tasks/" + baselineFile));
        var desktop = XDocument.Load(Path.Combine(root, $"packaging/windows/Package.{channel}.appxmanifest"));
        XNamespace ns = "http://schemas.microsoft.com/appx/manifest/foundation/windows10";
        var oldIdentity = baseline.Root!.Element(ns + "Identity")!;
        var identity = desktop.Root!.Element(ns + "Identity")!;
        foreach (var name in new[] { "Name", "Publisher", "ProcessorArchitecture" })
            Assert.Equal((string?)oldIdentity.Attribute(name), (string?)identity.Attribute(name));
        Assert.Equal(version, (string?)identity.Attribute("Version"));
        Assert.True(Version.Parse((string)identity.Attribute("Version")!) >
            Version.Parse((string)oldIdentity.Attribute("Version")!));
        Assert.Equal(baseline.Root.Element(ns + "Properties")!.ToString(),
            desktop.Root.Element(ns + "Properties")!.ToString());
        Assert.Equal(baseline.Root.Element(ns + "Dependencies")!.ToString(),
            desktop.Root.Element(ns + "Dependencies")!.ToString());
        if (channel == "Production")
        {
            XNamespace phone = "http://schemas.microsoft.com/appx/2014/phone/manifest";
            Assert.Equal(baseline.Root.Element(phone + "PhoneIdentity")!.ToString(),
                desktop.Root.Element(phone + "PhoneIdentity")!.ToString());
        }
        var app = desktop.Descendants(ns + "Application").Single();
        Assert.Equal((string?)baseline.Descendants(ns + "Application").Single().Attribute("Id"), (string?)app.Attribute("Id"));
        Assert.Equal("Windows.FullTrustApplication", (string?)app.Attribute("EntryPoint"));
        Assert.Equal("Openza.Tasks.Desktop.exe", (string?)app.Attribute("Executable"));
        XNamespace uap3 = "http://schemas.microsoft.com/appx/manifest/uap/windows10/3";
        var aliasExtension = app.Descendants(uap3 + "Extension").Single();
        Assert.Equal("windows.appExecutionAlias", (string?)aliasExtension.Attribute("Category"));
        Assert.Equal("openza.exe", (string?)aliasExtension.Attribute("Executable"));
        XNamespace desktopAlias = "http://schemas.microsoft.com/appx/manifest/desktop/windows10";
        Assert.Equal(channel == "Dev" ? "openza-dev.exe" : "openza.exe",
            (string?)aliasExtension.Descendants(desktopAlias + "ExecutionAlias").Single().Attribute("Alias"));
        // Quick add's start-at-sign-in switch: present but off until the person turns it on.
        var startup = app.Descendants(desktopAlias + "Extension").Single(e => (string?)e.Attribute("Category") == "windows.startupTask");
        Assert.Equal("Openza.Tasks.Desktop.exe", (string?)startup.Attribute("Executable"));
        var startupTask = startup.Element(desktopAlias + "StartupTask")!;
        Assert.Equal(Openza.Tasks.Desktop.Services.QuickAdd.StartAtSignIn.TaskId, (string?)startupTask.Attribute("TaskId"));
        Assert.Equal("false", (string?)startupTask.Attribute("Enabled"));
        XNamespace restricted = "http://schemas.microsoft.com/appx/manifest/foundation/windows10/restrictedcapabilities";
        Assert.Contains(desktop.Descendants(restricted + "Capability"), c => (string?)c.Attribute("Name") == "runFullTrust");
        foreach (var attribute in desktop.Descendants().Attributes().Where(a => a.Value.StartsWith("Assets\\", StringComparison.Ordinal)))
            Assert.True(File.Exists(Path.Combine(root, "src/Openza.Tasks", attribute.Value.Replace('\\', Path.DirectorySeparatorChar))));
    }
}
