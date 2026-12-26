using System.Text.Json;
using OpenUninstall.Core;
using Xunit;

namespace OpenUninstall.Host.Tests;

public class HostPolicyTests
{
    [Theory]
    [InlineData(1920, 1040, 1220, 780, 980, 620)]
    [InlineData(1252, 552, 1220, 552, 980, 552)]
    [InlineData(800, 535, 800, 535, 800, 535)]
    [InlineData(1024, 720, 1024, 720, 980, 620)]
    public void WindowAndMinimumFitTheAvailableDesktop(double w, double h,
        double width, double height, double minWidth, double minHeight)
    {
        var options = StartupOptions.Parse([]);
        Assert.Equal((width, height, minWidth, minHeight), options.InitialBounds(w, h));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(2)]
    public void PreviewKeepsRequestedPixelsEvenOnAShortDesktop(double dpi)
    {
        var options = StartupOptions.Parse(["--offscreen", "--size", "1920x1080", "--zoom", "150"]);
        var bounds = options.InitialBounds(1252, 552, dpi, dpi);
        Assert.Equal(1920, bounds.Width * dpi, 6);
        Assert.Equal(1080, bounds.Height * dpi, 6);
        Assert.Equal(bounds.Width, bounds.MinWidth);
        Assert.Equal(bounds.Height, bounds.MinHeight);
    }

    [Fact]
    public void PreviewGeometryIsOnlyForReadOnlyOffscreenCapture()
    {
        var options = StartupOptions.Parse(["--offscreen", "--size", "980x620", "--zoom", "125"]);
        Assert.Equal(980, options.PreviewWidth);
        Assert.Equal(620, options.PreviewHeight);
        Assert.Equal(125, options.PreviewZoom);
        Assert.True(new HostPolicy(options, null, false, false).ReadOnly);
        Assert.Throws<ArgumentException>(() => StartupOptions.Parse(["--size", "980x620"]));
        Assert.Throws<ArgumentException>(() => StartupOptions.Parse(["--zoom", "100"]));
    }

    [Theory]
    [InlineData("--size", "980x619")]
    [InlineData("--size", "99999x780")]
    [InlineData("--size", "980x620x5")]
    [InlineData("--zoom", "0")]
    [InlineData("--zoom", "201")]
    public void PreviewRejectsInvalidGeometry(string flag, string value) =>
        Assert.Throws<ArgumentException>(() => StartupOptions.Parse(["--offscreen", flag, value]));

    [Fact]
    public void ReleaseIgnoresEnvironmentAndPinsOneDocumentIncludingQuery()
    {
        var options = StartupOptions.Parse(["--query", "测试 &x=#?+", "--select", "a", "--view", "apps", "--theme", "light"]);
        var policy = new HostPolicy(options, "http://localhost:5173", debug: false, elevated: false);
        Assert.Equal("https://app.local/index.html?query=%E6%B5%8B%E8%AF%95%20%26x%3D%23%3F%2B&select=a&view=apps&theme=light",
            policy.EntryUrl);
        Assert.True(policy.IsEntry(policy.EntryUrl));
        Assert.False(policy.IsEntry("https://app.local/index.html"));
        Assert.False(policy.IsEntry(policy.EntryUrl + "#different"));
        Assert.False(policy.IsEntry("http://localhost:5173/index.html"));
        Assert.False(policy.IsEntry("https://app.local/other.html"));
        Assert.True(policy.AllowsResource("https://app.local/assets/a.js"));
        Assert.False(policy.AllowsResource("https://app.local@other.invalid/a.js"));
        Assert.False(policy.AllowsResource("https://app.local.evil.invalid/a.js"));
        Assert.False(policy.AllowsResource("https://app.local:1234/a.js"));
        Assert.False(policy.AllowsResource("file:///C:/temp"));
    }

    [Theory]
    [InlineData("file:///C:/dev")]
    [InlineData("https://example.invalid/")]
    [InlineData("http://user@localhost:5173/")]
    [InlineData("http://127.0.0.1:5173/x")]
    [InlineData("http://localhost:5173/?test")]
    [InlineData("http://localhost:5173/#test")]
    public void InvalidDeveloperOriginIsNeverTrusted(string value) =>
        Assert.Throws<ArgumentException>(() => new HostPolicy(new(), value, debug: true, elevated: false));

    [Fact]
    public void AutomationAndDebugCannotUseSideEffects()
    {
        const string dev = "http://127.0.0.1:5173";
        var elevated = new HostPolicy(new(), dev, debug: true, elevated: true);
        Assert.False(elevated.Development);
        Assert.True(elevated.IsEntry("https://app.local/index.html"));
        var debug = new HostPolicy(new(), dev, debug: true, elevated: false);
        Assert.True(debug.IsEntry(dev + "/index.html"));
        Assert.False(debug.IsEntry(elevated.EntryUrl));
        var automatic = new HostPolicy(StartupOptions.Parse(["--OFFSCREEN"]), dev, debug: true, elevated: false);
        Assert.False(automatic.Development);
        Assert.False(automatic.AllowsMethod("window.close"));
        foreach (var method in new[] { "apps.uninstallBatch", "junk.clean", "recovery.restore", "system.relaunchAdmin",
                     "system.copyText", "system.revealPath", "system.openFolder", "apps.cancelUninstall", "future.method" })
        {
            Assert.False(automatic.AllowsMethod(method));
            Assert.False(debug.AllowsMethod(method));
        }
        Assert.True(automatic.AllowsMethod("apps.list"));
        Assert.True(debug.AllowsMethod("system.setThemeMode"));
        Assert.True(HostPolicy.IsWrite("apps.uninstallBatch"));
        Assert.True(HostPolicy.IsWrite("junk.clean"));
        Assert.True(HostPolicy.IsWrite("recovery.restore"));
        Assert.False(HostPolicy.IsWrite("apps.cancelUninstall"));
    }

    [Fact]
    public void IconHandlerRequiresExactEndpointAndOneId()
    {
        const string valid = "https://icons.openuninstall.local/icon?id=0123abcdefABCDEF";
        Assert.True(HostPolicy.TryGetIconId("GET", valid, out var id));
        Assert.Equal("0123abcdefABCDEF", id);
        Assert.False(HostPolicy.TryGetIconId("POST", valid, out _));
        Assert.False(HostPolicy.TryGetIconId("GET", valid + "&id=1234", out _));
        Assert.False(HostPolicy.TryGetIconId("GET", valid.Replace("/icon?", "/other?"), out _));
        Assert.False(HostPolicy.TryGetIconId("GET", valid.Replace(".local/", ".local@other.invalid/"), out _));
        Assert.False(HostPolicy.TryGetIconId("GET", valid + "%2f", out _));
    }

    [Fact]
    public void ScreenshotRequiresTrustedSuccessfulNavigation()
    {
        var policy = new HostPolicy(StartupOptions.Parse(["--offscreen"]), null, debug: false, elevated: false);
        Assert.True(policy.NavigationSucceeded(true, 200, policy.EntryUrl));
        Assert.True(policy.NavigationSucceeded(true, 0, policy.EntryUrl));
        Assert.False(policy.NavigationSucceeded(false, 0, policy.EntryUrl));
        Assert.False(policy.NavigationSucceeded(true, 404, policy.EntryUrl));
        Assert.False(policy.NavigationSucceeded(true, 302, policy.EntryUrl));
        Assert.False(policy.NavigationSucceeded(true, 200, "https://app.local/failure.html"));
    }

    [Fact]
    public void MutationFlagsAreStrictBooleans()
    {
        using var doc = JsonDocument.Parse("""{"apply":"true","silent":null,"autoScanJunk":1,"allowCritical":false}""");
        foreach (var key in new[] { "apply", "silent", "autoScanJunk", "missing" })
            Assert.Throws<ArgumentException>(() => HostPolicy.RequiredBoolean(doc.RootElement, key));
        Assert.False(HostPolicy.RequiredBoolean(doc.RootElement, "allowCritical"));
    }

    [Fact]
    public void PlanTokensUseOrdinalKeysAndPreserveSelectedOrder()
    {
        using var doc = JsonDocument.Parse("""{"appIds":["b","a"],"planTokens":{"a":"first","b":"second"}}""");
        var ids = HostPolicy.ReadIds(doc.RootElement, "appIds");
        var tokens = HostPolicy.ReadPlanTokens(doc.RootElement, ids);
        Assert.Equal(new[] { "b", "a" }, ids);
        Assert.Equal("second", tokens[ids[0]]);
        Assert.Equal("first", tokens[ids[1]]);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"planTokens":null}""")]
    [InlineData("""{"planTokens":[]}""")]
    [InlineData("""{"planTokens":{"a":"A"}}""")]
    [InlineData("""{"planTokens":{"a":"A","b":" "}}""")]
    [InlineData("""{"planTokens":{"a":"A","b":null}}""")]
    [InlineData("""{"planTokens":{"a":"A","b":123}}""")]
    [InlineData("""{"planTokens":{"a":"A","B":"B"}}""")]
    [InlineData("""{"planTokens":{"a":"A","b":"B","c":"C"}}""")]
    [InlineData("""{"planTokens":{"a":"A","b":"B","b":"C"}}""")]
    public void PartialAmbiguousOrMalformedPlansRejectEntireBatch(string json)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.Throws<ArgumentException>(() => HostPolicy.ReadPlanTokens(doc.RootElement, ["a", "b"]));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("""["a",""]""")]
    [InlineData("""["a"," "]""")]
    [InlineData("""["a",null]""")]
    [InlineData("""["a",1]""")]
    [InlineData("""["a","a"]""")]
    public void InvalidIdsAreNeverSilentlyDropped(string ids)
    {
        using var doc = JsonDocument.Parse("{\"appIds\":" + ids + "}");
        Assert.Throws<ArgumentException>(() => HostPolicy.ReadIds(doc.RootElement, "appIds"));
    }

    [Fact]
    public void DuplicateParametersCannotChangeOperation()
    {
        using var doc = JsonDocument.Parse("""{"apply":false,"apply":true}""");
        Assert.Throws<ArgumentException>(() => HostPolicy.RequireObject(doc.RootElement));
    }

    [Theory]
    [InlineData(false, true, true, 0, false)]
    [InlineData(true, false, true, 0, false)]
    [InlineData(true, true, false, 0, false)]
    [InlineData(true, true, true, 1, false)]
    [InlineData(true, true, true, 0, true)]
    public async Task RecoveryDoesNotApplyUnlessRequestedAndPreviewSucceeded(bool requested, bool ok,
        bool dryRun, int failed, bool expectedWrite)
    {
        var calls = new List<bool>();
        var gate = new RecoveryGate();
        var file = typeof(HostPolicyTests).Assembly.Location;
        if (requested)
            await gate.RestoreAsync("batch", file, false, _ => Task.FromResult(new RestoreResultDto
            {
                Ok = true, DryRun = true
            }));
        await gate.RestoreAsync("batch", file, requested, execute =>
        {
            calls.Add(execute);
            return Task.FromResult(new RestoreResultDto { Ok = ok, DryRun = dryRun, Failed = failed });
        });
        Assert.Equal(expectedWrite ? new[] { false, true } : new[] { false }, calls);
    }
}
