using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using Xunit;

namespace OpenUninstall.Tests;

public sealed class RuntimeDependencyTests
{
    private static readonly string[] Excluded =
        ["ObjectListView", "System.Windows.Forms", "System.Windows.Forms.Primitives",
            "Newtonsoft.Json", "System.ServiceProcess.ServiceController"];

    [Theory]
    [InlineData("KlocTools")]
    [InlineData("UninstallTools")]
    [InlineData("SteamHelper")]
    [InlineData("StoreAppHelper")]
    [InlineData("OculusHelper")]
    public void EngineAndHelpersDoNotReferenceLegacyUiOrOculusPackages(string name)
    {
        var assembly = Assembly.Load(name);
        Assert.DoesNotContain(assembly.GetReferencedAssemblies(), dependency => Excluded.Contains(dependency.Name));
        Assert.DoesNotContain(assembly.GetManifestResourceNames(), resource =>
            resource.Contains(".Controls.") || resource.Contains(".Forms.") ||
            resource.Contains(".Dialogs.") || resource.EndsWith(".Properties.Resources.resources"));
    }

    [Theory]
    [InlineData("SteamHelper")]
    [InlineData("StoreAppHelper")]
    [InlineData("OculusHelper")]
    public void HelperRuntimeGraphsExcludeUnusedPackagesEvenWhenNoMethodReferencesThem(string name)
    {
        // The test runner has its own Newtonsoft.Json dependency. Check the actual helper graph.
        var path = Path.Combine(AppContext.BaseDirectory, name + ".deps.json");
        using var manifest = JsonDocument.Parse(File.ReadAllBytes(path));
        var libraries = manifest.RootElement.GetProperty("libraries").EnumerateObject();
        Assert.DoesNotContain(libraries, library => Excluded.Contains(library.Name.Split('/')[0]));
    }

    [Theory]
    [InlineData("SteamHelper")]
    [InlineData("StoreAppHelper")]
    [InlineData("OculusHelper")]
    public void HelpersKeepX64AppHosts(string name)
    {
        using var file = File.OpenRead(Path.Combine(AppContext.BaseDirectory, name + ".exe"));
        using var pe = new PEReader(file);
        Assert.Equal(Machine.Amd64, pe.PEHeaders.CoffHeader.Machine);
    }

    [Theory]
    [InlineData("SteamHelper")]
    [InlineData("OculusHelper")]
    public void HelpersResolveTheWindowsManagementImplementationInTheSharedDirectory(string name)
    {
        var path = Path.Combine(AppContext.BaseDirectory, name + ".deps.json");
        using var manifest = JsonDocument.Parse(File.ReadAllBytes(path));
        var root = manifest.RootElement;
        var target = root.GetProperty("runtimeTarget").GetProperty("name").GetString()!;
        var assets = root.GetProperty("targets").GetProperty(target).GetProperty("System.Management/8.0.0");
        var windows = assets.GetProperty("runtimeTargets").GetProperty("runtimes/win/lib/net8.0/System.Management.dll");
        Assert.Equal("win", windows.GetProperty("rid").GetString());
        Assert.Equal("runtime", windows.GetProperty("assetType").GetString());
    }

    private static (string? Name, string? Version, bool IsCore, string? LaunchFile) ReadManifest(string json)
    {
        var manager = Assembly.Load("OculusHelper").GetType("OculusHelper.OculusManager", true)!;
        var read = manager.GetMethod("ReadManifest", BindingFlags.NonPublic | BindingFlags.Static)!;
        return ((string?, string?, bool, string?))read.Invoke(null, [json])!;
    }

    [Fact]
    public void ManifestPreservesNamesLaunchPathAndCoreFlagWithoutParsingNestedMetadata()
    {
        var fields = ReadManifest("""
            {"canonicalName":"游戏-demo", "version":"1.02.003", "isCore":true,
             "launchFile":"bin\\game.exe", "other":{"canonicalName":"other", "isCore":false}}
            """);
        Assert.Equal(("游戏-demo", "1.02.003", true, @"bin\game.exe"), fields);
    }

    [Fact]
    public void ManifestSupportsNumericVersionsStringFlagsAndOptionalFields()
    {
        var fields = ReadManifest("""{"canonicalName":"game", /* metadata */ "version":123, "isCore":"True",}""");
        Assert.Equal(("game", "123", true, (string?)null), fields);
        var minimal = ReadManifest("""{"canonicalName":"game", "launchFile":null}""");
        Assert.Equal(("game", (string?)null, false, (string?)null), minimal);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("""{"canonicalName":"game","canonicalName":"other"}""")]
    [InlineData("""{"canonicalName":"game","isCore":true,"isCore":false}""")]
    [InlineData("""{"canonicalName":{"nested":"game"}}""")]
    public void InvalidOrAmbiguousManifestIsSkippedByTheJsonExceptionHandler(string json)
    {
        var error = Assert.Throws<TargetInvocationException>(() => ReadManifest(json));
        Assert.IsAssignableFrom<JsonException>(error.InnerException);
    }
}
