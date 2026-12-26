using System.Reflection;
using Microsoft.Win32;
using UninstallTools;
using UninstallTools.Factory;
using Xunit;
using Callback = UninstallTools.ListGenerationProgress.ListGenerationCallback;

namespace OpenUninstall.Tests;

public sealed class InventoryDiagnosticsTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory($"ou-discovery-{Guid.NewGuid():N}-");
    public void Dispose() => _root.Delete(recursive: true);

    private const BindingFlags Static = BindingFlags.NonPublic | BindingFlags.Static;
    private static object? Call(Type type, string name, params object?[] args) =>
        type.GetMethod(name, Static)!.Invoke(null, args);

    private static IList<ApplicationUninstallerEntry> Inventory(Type type, string name, params object?[] args) =>
        (IList<ApplicationUninstallerEntry>)Call(type, name, args)!;

    private static bool Incomplete(IList<ApplicationUninstallerEntry> rows) =>
        rows.GetType().GetProperty("IsIncomplete")?.GetValue(rows) is true;

    private string FileAt(string relative, string value = "")
    {
        var path = Path.Combine(_root.FullName, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, value);
        return path;
    }

    [Fact]
    public void CallbackOverloadPreservesExistingEntryPoint()
    {
        var type = typeof(ApplicationUninstallerFactory);
        Assert.NotNull(type.GetMethod("GetUninstallerEntries", [typeof(Callback)]));
        Assert.NotNull(type.GetMethod("GetUninstallerEntries", [typeof(Callback), typeof(Action<Type>)]));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \r\n")]
    [InlineData("Error: query failed\r\n")]
    [InlineData("unexpected format")]
    public void StoreFailureIsNotEvidenceOfRemoval(string? output)
    {
        var rows = Inventory(typeof(StoreAppFactory), "ParseInventory", output);
        Assert.Empty(rows);
        Assert.True(Incomplete(rows));
    }

    [Fact]
    public void OnlyConfirmedEmptyStoreQueryIsACompleteInventory()
    {
        var rows = Inventory(typeof(StoreAppFactory), "ParseInventory", "#OU-Store-v1 0\r\n");
        Assert.Empty(rows);
        Assert.False(Incomplete(rows));
    }

    [Theory]
    [InlineData("1", false)]
    [InlineData("0", true)]
    [InlineData("2", true)]
    [InlineData("-1", true)]
    [InlineData("1 extra", true)]
    [InlineData("1\n#OU-Store-v1 1", true)]
    public void StoreTruncationMustNotProveRemovalOfAMissingPackage(string count, bool failed)
    {
        var output = "FullName: Fixture.App_1.0.0.0_x64__8wekyb3d8bbwe\n" +
                     $"InstalledLocation: {_root.FullName}\nIsProtected: true\n\n#OU-Store-v1 {count}\n";
        var rows = Inventory(typeof(StoreAppFactory), "ParseInventory", output);
        Assert.True(Assert.Single(rows).IsProtected);
        Assert.Equal(failed, Incomplete(rows));
    }

    [Fact]
    public void StoreProductionRequiresAFinalCountAndDistinctPackageIdentities()
    {
        var app = "FullName: Fixture.App_1.0.0.0_x64__8wekyb3d8bbwe\n" +
                  $"InstalledLocation: {_root.FullName}\nIsProtected: true\n\n";
        IList<ApplicationUninstallerEntry> Query(string output) =>
            Inventory(typeof(StoreAppFactory), "ReadCompletedQuery", output);
        Assert.True(Incomplete(Query(app)));
        Assert.True(Incomplete(Query(app + app + "#OU-Store-v1 2\n")));
        Assert.True(Incomplete(Query("garbage\n#OU-Store-v1 0\n")));
        Assert.False(Incomplete(Query(app + "#OU-Store-v1 1\n")));
        Assert.False(Incomplete(Query("#OU-Store-v1 0\n")));
    }

    [Fact]
    public void StoreInvalidRecordDoesNotSuppressValidProtectedPackage()
    {
        var output = "FullName: bad\nFullName: duplicate\n\nFullName: Fixture.App_1.0.0.0_x64__8wekyb3d8bbwe\n" +
                     $"InstalledLocation: {_root.FullName}\nIsProtected: invalid\n\n";
        var rows = Inventory(typeof(StoreAppFactory), "ParseInventory", output);
        var item = Assert.Single(rows);
        Assert.True(item.IsProtected);
        Assert.False(item.UninstallPossible);
        Assert.False(Incomplete(rows));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", false)]
    [InlineData("Error: failed", true)]
    public void EmptyOculusLibraryDiffersFromFailedQuery(string? output, bool failed)
    {
        var rows = Inventory(typeof(OculusFactory), "ParseInventory", output);
        Assert.Empty(rows);
        Assert.Equal(failed, Incomplete(rows));
    }

    [Fact]
    public void MissingHelperOutputReachesStoreDiagnostics()
    {
        var tools = typeof(StoreAppFactory).Assembly.GetType("UninstallTools.Factory.FactoryTools", true)!;
        var output = Call(tools, "StartHelperAndReadOutput", Path.Combine(_root.FullName, "missing.exe"), "/query");
        Assert.Null(output);
        Assert.True(Incomplete(Inventory(typeof(StoreAppFactory), "ParseInventory", output)));
    }

    [Theory]
    [InlineData(false, false, null, 0, false)]
    [InlineData(true, false, null, 0, true)]
    [InlineData(true, true, null, 0, true)]
    [InlineData(true, true, "", 1, false)]
    [InlineData(true, true, "unrecognized", 1, true)]
    public void SteamChecksClientAndListSeparately(bool registered, bool located, string? output, int count, bool failed)
    {
        FileAt("Steam.exe");
        var queries = new List<string>();
        string? Query(string args)
        {
            queries.Add(args);
            return args == "steam" ? (located ? _root.FullName : null) : output;
        }
        var rows = Inventory(typeof(SteamFactory), "ReadInventory", registered, (Func<string, string?>)Query);
        Assert.Equal(registered ? (located ? ["steam", "l /i"] : ["steam"]) : Array.Empty<string>(), queries);
        Assert.Equal(count, rows.Count);
        Assert.Equal(failed, Incomplete(rows));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    public void ChocolateyAbsentVersusBrokenLayout(bool executable, bool library, bool failed)
    {
        if (executable) FileAt(@"choco\bin\choco.exe");
        if (library) _root.CreateSubdirectory(@"choco\lib");
        var rows = Inventory(typeof(ChocolateyFactory), "ReadInventory", Path.Combine(_root.FullName, "choco"));
        Assert.Empty(rows);
        Assert.Equal(failed, Incomplete(rows));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    public void ScoopAbsentVersusBrokenLayout(bool shim, bool apps, bool failed)
    {
        if (shim) FileAt(@"user\shims\scoop.ps1");
        if (apps) _root.CreateSubdirectory(@"user\apps");
        var rows = Inventory(typeof(ScoopFactory), "ReadInventory",
            Path.Combine(_root.FullName, "user"), Path.Combine(_root.FullName, "machine"));
        Assert.Equal(shim ? 1 : 0, rows.Count);
        Assert.Equal(failed, Incomplete(rows));
    }

    [Fact]
    public void ScoopUnreadableGlobalScopeKeepsUserRows()
    {
        FileAt(@"user\shims\scoop.ps1");
        FileAt(@"user\apps\editor\current\install.json", "{}");
        FileAt(@"user\apps\editor\current\manifest.json", """{"version":"1.0"}""");
        FileAt(@"machine\apps"); // A file in place of the directory forces enumeration to fail.
        var rows = Inventory(typeof(ScoopFactory), "ReadInventory",
            Path.Combine(_root.FullName, "user"), Path.Combine(_root.FullName, "machine"));
        Assert.Contains(rows, e => e.RatingId == "Scoop editor");
        Assert.True(Incomplete(rows));
    }

    [Fact]
    public void ChocolateyMalformedSiblingIsIsolated()
    {
        FileAt(@"bin\choco.exe");
        FileAt(@"lib\broken\broken.nupkg");
        FileAt(@"lib\broken\broken.nuspec", "<");
        FileAt(@"lib\fixture\fixture.nupkg");
        FileAt(@"lib\fixture\fixture.nuspec",
            "<package><metadata><id>fixture</id><version>1.0</version></metadata></package>");
        var rows = Inventory(typeof(ChocolateyFactory), "ReadInventory", _root.FullName);
        Assert.Equal("Choco fixture", Assert.Single(rows).RatingId);
        Assert.False(Incomplete(rows));
    }

    [Theory]
    [InlineData(true, "missing", false)]
    [InlineData(false, "missing", true)]
    [InlineData(true, "denied", false)]
    [InlineData(false, "denied", false)]
    [InlineData(false, "io", false)]
    public void RegistryRootsDistinguishMissingFromUnreadable(bool required, string state, bool complete)
    {
        Func<RegistryKey?> open = () => state switch
        {
            "missing" => null,
            "denied" => throw new UnauthorizedAccessException(),
            _ => throw new IOException()
        };
        var keys = new List<KeyValuePair<RegistryKey, bool>>();
        Assert.Equal(complete, Call(typeof(RegistryFactory), "TryEnumerateRoot", open, required, true, keys));
        Assert.Empty(keys);
    }

    [Fact]
    public void DirectoryRootFailureDiffersFromEmptyRoot()
    {
        var failures = 0;
        var empty = _root.CreateSubdirectory("empty");
        var missing = new DirectoryInfo(Path.Combine(_root.FullName, "missing"));
        var wrongType = new DirectoryInfo(FileAt("not-a-directory"));
        foreach (var root in new[] { empty, missing, wrongType })
        {
            var directories = (IEnumerable<DirectoryInfo>)Call(typeof(DirectoryFactory), "EnumerateProgramRoot",
                root, (Action)(() => failures++))!;
            Assert.Empty(directories);
        }
        Assert.Equal(2, failures);
    }

    // Open generic types cannot be activated by normal provider discovery. Only these tests close the type.
    private sealed record BrokenConstructor;
    private sealed record BrokenEnableCheck;
    private sealed record QueryTimeout;
    private sealed record NullResult;
    private sealed record PartialResult;
    private sealed record Disabled;
    private sealed record Empty;
    private sealed record Valid;

    private sealed class Probe<T> : IIndependantUninstallerFactory
    {
        public Probe()
        {
            if (typeof(T) == typeof(BrokenConstructor)) throw new IOException();
        }

        public bool IsEnabled() => typeof(T) == typeof(BrokenEnableCheck)
            ? throw new InvalidOperationException() : typeof(T) != typeof(Disabled);
        public string DisplayName => "probe";

        public IList<ApplicationUninstallerEntry> GetUninstallerEntries(Callback progressCallback)
        {
            if (typeof(T) == typeof(QueryTimeout)) throw new TimeoutException();
            if (typeof(T) == typeof(NullResult)) return null!;
            if (typeof(T) == typeof(Empty)) return [];
            if (typeof(T) == typeof(PartialResult))
            {
                var partial = Inventory(typeof(StoreAppFactory), "ParseInventory", "");
                partial.Add(new ApplicationUninstallerEntry { DisplayName = "survivor" });
                return partial;
            }
            return [new ApplicationUninstallerEntry { DisplayName = typeof(T).Name }];
        }
    }

    private static (IList<ApplicationUninstallerEntry> Rows, Type[] Failed) RunBatch(bool parallel, params Type[] types)
    {
        var caller = Environment.CurrentManagedThreadId;
        var failed = new List<Type>();
        Func<Action<Type>, IList<ApplicationUninstallerEntry>> discover = record =>
            Inventory(typeof(ApplicationUninstallerFactory), "GetMiscUninstallerEntries",
                (Callback)(_ => { }), types, parallel, record);
        Action<Type> report = source =>
        {
            Assert.Equal(caller, Environment.CurrentManagedThreadId);
            failed.Add(source);
        };
        var rows = Inventory(typeof(ApplicationUninstallerFactory), "CollectInventory", discover, report);
        return (rows, failed.ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailuresKeepTheirSourceAndOtherProvidersSurvive(bool parallel)
    {
        Type[] broken = [typeof(Probe<BrokenConstructor>), typeof(Probe<BrokenEnableCheck>),
                         typeof(Probe<QueryTimeout>), typeof(Probe<NullResult>)];
        var (rows, failed) = RunBatch(parallel, [.. broken, typeof(Probe<Disabled>), typeof(Probe<Empty>), typeof(Probe<Valid>)]);
        Assert.Equal(nameof(Valid), Assert.Single(rows).DisplayName);
        Assert.Equal(broken.Length, failed.Length);
        Assert.True(broken.ToHashSet().SetEquals(failed));
        Assert.Empty(RunBatch(parallel, typeof(Probe<Empty>), typeof(Probe<Valid>)).Failed);
    }

    [Fact]
    public async Task OverlappingBatchesKeepTheirOwnFailures()
    {
        var first = Task.Run(() => RunBatch(true, typeof(Probe<Empty>), typeof(Probe<NullResult>)));
        var second = Task.Run(() => RunBatch(true, typeof(Probe<QueryTimeout>), typeof(Probe<Empty>)));
        var results = await Task.WhenAll(first, second);
        Assert.Equal(typeof(Probe<NullResult>), Assert.Single(results[0].Failed));
        Assert.Equal(typeof(Probe<QueryTimeout>), Assert.Single(results[1].Failed));
    }

    [Fact]
    public void IncompleteRowsSurviveAndRepeatedFailuresAreReportedOnce()
    {
        var (rows, failed) = RunBatch(true, typeof(Probe<PartialResult>), typeof(Probe<NullResult>), typeof(Probe<NullResult>));
        Assert.Equal("survivor", Assert.Single(rows).DisplayName);
        Assert.Equal(2, failed.Length);
        Assert.Contains(typeof(Probe<PartialResult>), failed);
        Assert.Contains(typeof(Probe<NullResult>), failed);
    }

    private sealed class FaultingPrimary : IUninstallerFactory
    {
        public IList<ApplicationUninstallerEntry> GetUninstallerEntries(Callback progressCallback)
        {
            progressCallback?.Invoke(null!);
            throw new IOException("fixture enumeration failure");
        }
    }

    [Fact]
    public void PrimaryFailureIsReportedWithoutChangingLegacyOrCallbackExceptions()
    {
        var failed = new List<Type>();
        var factory = new FaultingPrimary();
        var type = typeof(ApplicationUninstallerFactory);
        var rows = Inventory(type, "ReadFactory", factory, null, (Action<Type>)failed.Add);
        Assert.Empty(rows);
        Assert.Equal(typeof(FaultingPrimary), Assert.Single(failed));

        var legacy = Assert.Throws<TargetInvocationException>(() => Call(type, "ReadFactory", factory, null, null));
        Assert.IsType<IOException>(legacy.InnerException);
        Callback progress = _ => throw new InvalidOperationException("observer failure");
        var observer = Assert.Throws<TargetInvocationException>(() =>
            Call(type, "ReadFactory", factory, progress, (Action<Type>)failed.Add));
        Assert.IsType<InvalidOperationException>(observer.InnerException);
        Assert.Single(failed);
    }

    [Fact]
    public void ConcurrentWorkerNullMustFailClosed()
        => Assert.IsType<InvalidOperationException>(WorkerFailure(_ => null!));

    [Fact]
    public void ConcurrentWorkerExceptionsAndCancellationStillPropagate()
    {
        Assert.IsType<IOException>(WorkerFailure(_ => throw new IOException()));
        Assert.IsType<OperationCanceledException>(WorkerFailure(_ => throw new OperationCanceledException()));
    }

    private static Exception? WorkerFailure(Func<Callback, List<ApplicationUninstallerEntry>> run)
    {
        var type = typeof(ApplicationUninstallerFactory).Assembly.GetType("UninstallTools.Factory.ConcurrentApplicationFactory", true)!;
        using var worker = (IDisposable)Activator.CreateInstance(type, run)!;
        var progress = Activator.CreateInstance(typeof(ListGenerationProgress), BindingFlags.NonPublic | BindingFlags.Instance,
            null, [0, 1, "fixture"], null);
        type.GetMethod("Start")!.Invoke(worker, null);
        var error = Assert.Throws<TargetInvocationException>(() =>
            type.GetMethod("GetResults")!.Invoke(worker, [(Callback)(_ => { }), progress]));
        return error.InnerException;
    }
}
