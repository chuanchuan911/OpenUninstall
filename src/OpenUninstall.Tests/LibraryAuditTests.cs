using System.Buffers.Binary;
using Klocman.Tools;
using Xunit;

namespace OpenUninstall.Tests;

public sealed class LibraryAuditTests
{
    [Fact]
    public void XmlExportRemovesConsecutiveInvalidCharactersWithoutLosingValidPairs()
    {
        const string expected = "中🧪\r\n\t文";
        Assert.Equal(expected, SerializationTools.SanitizeInvalidXmlCharacters("\0\u0001" + expected + "\0\0"));
        Assert.Equal(expected, SerializationTools.SanitizeInvalidXmlCharacters("\ud800" + expected + "\udfff"));
        Assert.Same(expected, SerializationTools.SanitizeInvalidXmlCharacters(expected));
    }

    [Fact]
    public void RepeatedInventoryCacheSavesReuseTheSerializerAndRoundTrip()
    {
        using var test = new TestEnvironment();
        var file = Path.Combine(Path.GetTempPath(), "inventory.xml");
        var item = new UninstallTools.ApplicationUninstallerEntry { DisplayName = "缓存 🧪", RatingId = "fixture" };
        var cache = new UninstallTools.Factory.ApplicationUninstallerFactoryCache(file);
        cache.TryCacheItem(item);
        cache.Save();
        static int DynamicSerializers() => AppDomain.CurrentDomain.GetAssemblies()
            .Count(a => a.IsDynamic && a.GetName().Name == "Microsoft.GeneratedCode");
        var before = DynamicSerializers();
        for (var i = 0; i < 8; i++) cache.Save();
        Assert.Equal(before, DynamicSerializers());
        var fresh = new UninstallTools.Factory.ApplicationUninstallerFactoryCache(file);
        fresh.Read();
        Assert.Equal(item.DisplayName, fresh.TryGetCachedItem(item)?.DisplayName);
    }

    [Theory]
    [InlineData(@"C:\Apps\Example", @"C:\Apps\Example2\run.exe")]
    [InlineData(@"C:\Apps\Example", @"C:\Apps\Example\..\Other\run.exe")]
    [InlineData(@"C:\Apps\Example", "C:\\Apps\\Example\\bad\0name")]
    [InlineData(@"C:\Apps\Example", @"C:\Apps\Example\*.exe")]
    [InlineData(@"C:\Apps\Example", @"C:\Apps\Example\run.exe:stream")]
    [InlineData(@"C:\Apps\Example", @"C:\Apps\Example\run.exe"" --flag")]
    [InlineData(@"C:\Apps\Example", "C:\\Apps\\Ex\u00ADample\\run.exe")]
    [InlineData(@"C:\Apps\Café", "C:\\Apps\\Cafe\u0301\\run.exe")]
    [InlineData(@"Apps\Example", @"Apps\Example\run.exe")]
    [InlineData(@"C:Example", @"C:Example\run.exe")]
    [InlineData(@"C:\", @"C:\Apps\Example")]
    [InlineData(@"C:\Apps\..", @"C:\Other\run.exe")]
    [InlineData(@"\\server\share\", @"\\server\share\unrelated\run.exe")]
    [InlineData(@"\\.\C:\Apps", @"\\.\C:\Apps\run.exe")]
    [InlineData(@"\\?\C:\Apps", @"\\?\C:\Apps\..\Other\run.exe")]
    [InlineData(@"\\server\share\App", @"server\share\App\run.exe")]
    [InlineData(@"\\server\share\App", @"\\other\share\App\run.exe")]
    [InlineData(@"C:\Apps\Example", @"C:\Apps\Example\.\")]
    public void UnrelatedOrAmbiguousTargetsAreNotChildren(string parent, string candidate)
    {
        Assert.False(PathTools.SubPathIsInsideBasePath(parent, candidate, true, false));
    }

    [Theory]
    [InlineData(@"C:\Apps\Example\", @"c:/apps/example/child/run.exe", false)]
    [InlineData(@"C:\Apps\Example", @"""C:\Apps\Example\run.exe""", false)]
    [InlineData(@"C:\Apps\Example", @"C:\Apps\Example\.\", true)]
    [InlineData(@"\\server\share\App", @"\\SERVER\share\App\sub\run.exe", false)]
    [InlineData(@"C:\Apps\Example", @"C:\Apps\Other\..\Example\run.exe", false)]
    public void AbsolutePathsKeepTheirRootAndSegmentBoundaries(string parent, string candidate, bool includeExact)
    {
        Assert.True(PathTools.SubPathIsInsideBasePath(parent, candidate, true, includeExact));
    }

    [Fact]
    public void RegistryComparisonRemainsIndependentOfFilesystemRules()
    {
        Assert.True(PathTools.SubPathIsInsideBasePath(@"HKCU\Software\App", @"hkcu\software\app\Settings", false, false));
        Assert.False(PathTools.SubPathIsInsideBasePath(@"HKCU\Software\App", @"HKCU\Software\App2", false, true));
    }

    [Theory]
    [InlineData(0x8664, MachineType.X64)]
    [InlineData(0x14c, MachineType.X86)]
    [InlineData(0xaa64, MachineType.ARM64)]
    [InlineData(0xA641, MachineType.ARM64)]
    [InlineData(0xA64E, MachineType.ARM64)]
    [InlineData(0x200, MachineType.Ia64)]
    [InlineData(0xffff, MachineType.Unknown)]
    public void MachineComesFromTheDeclaredPeHeader(int machine, MachineType expected)
    {
        const int peOffset = 2048;
        var data = new byte[peOffset + 24];
        "MZ"u8.CopyTo(data);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(0x3c), peOffset);
        "PE\0\0\x4c\x01"u8.CopyTo(data.AsSpan(0x80)); // DOS stub data, not the COFF header.
        "PE\0\0"u8.CopyTo(data.AsSpan(peOffset));
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(peOffset + 4), (ushort)machine);
        Assert.Equal(expected, ReadMachine(data));
    }

    [Theory]
    [InlineData(false, 0x80)]
    [InlineData(true, 0x20)]
    [InlineData(true, -1)]
    [InlineData(true, int.MaxValue)]
    [InlineData(true, 0x90)]
    public void InvalidHeadersNeverUseIncidentalSignatureBytes(bool hasDosHeader, int offset)
    {
        var data = new byte[256];
        if (hasDosHeader) "MZ"u8.CopyTo(data);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(0x3c), offset);
        "PE\0\0\x4c\x01"u8.CopyTo(data.AsSpan(0x80));
        Assert.Equal(MachineType.Unknown, ReadMachine(data));
    }

    private static MachineType ReadMachine(byte[] data)
    {
        var file = Path.Combine(Path.GetTempPath(), $"ou-library-{Guid.NewGuid():N}.exe");
        using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write))
            stream.Write(data);
        try { return FilesystemTools.CheckExecutableMachineType(file); }
        finally { File.Delete(file); }
    }
}
