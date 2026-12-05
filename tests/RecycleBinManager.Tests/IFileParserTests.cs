using System.Buffers.Binary;
using RecycleBinManager.Server.Services;
using Xunit;

namespace RecycleBinManager.Tests;

public class IFileParserTests
{
    [Fact]
    public void ParseBytes_Version1_ValidChinesePathAndMetadata()
    {
        var deletedAt = new DateTimeOffset(2025, 8, 15, 10, 30, 45, TimeSpan.Zero);
        var origPath = @"C:\Users\Alice\Documents\财务报表_2025.xlsx";
        var raw = TempTestWorkspace.BuildIFileV1(origPath, 987654321L, deletedAt);

        var meta = IFileParser.ParseBytes(raw);

        Assert.True(meta.IsValid);
        Assert.Equal(1, meta.Version);
        Assert.Equal(987654321L, meta.OriginalSizeBytes);
        Assert.Equal(deletedAt, meta.DeletedAtUtc);
        Assert.Equal(origPath, meta.OriginalPath);
        Assert.Null(meta.ParseError);
    }

    [Fact]
    public void ParseBytes_Version2_SupportsLongPathOver260Chars()
    {
        var deletedAt = new DateTimeOffset(2026, 2, 1, 8, 0, 0, TimeSpan.Zero);
        var deepSegment = new string('a', 80);
        var longPath = $@"D:\Projects\{deepSegment}\{deepSegment}\{deepSegment}\final_report.log";
        Assert.True(longPath.Length > 260);

        var raw = TempTestWorkspace.BuildIFileV2(longPath, 4096L, deletedAt);
        var meta = IFileParser.ParseBytes(raw);

        Assert.True(meta.IsValid);
        Assert.Equal(2, meta.Version);
        Assert.Equal(4096L, meta.OriginalSizeBytes);
        Assert.Equal(deletedAt, meta.DeletedAtUtc);
        Assert.Equal(longPath, meta.OriginalPath);
    }

    [Fact]
    public void ParseBytes_CorruptedHeaderAndTruncatedFiles_DetectedGracefully()
    {
        // Too short
        var tooShort = IFileParser.ParseBytes(new byte[10]);
        Assert.False(tooShort.IsValid);
        Assert.NotNull(tooShort.ParseError);

        // Unsupported version header
        var badHeader = new byte[64];
        BinaryPrimitives.WriteInt64LittleEndian(badHeader.AsSpan(0, 8), 99);
        var badHeaderMeta = IFileParser.ParseBytes(badHeader);
        Assert.False(badHeaderMeta.IsValid);
        Assert.Equal(99, badHeaderMeta.RawHeader);

        // V1 truncated (< 544 bytes)
        var v1Trunc = new byte[120];
        BinaryPrimitives.WriteInt64LittleEndian(v1Trunc.AsSpan(0, 8), 1);
        var v1TruncMeta = IFileParser.ParseBytes(v1Trunc);
        Assert.False(v1TruncMeta.IsValid);
        Assert.Equal(1, v1TruncMeta.Version);

        // V2 declared length exceeds actual file bytes
        var v2Trunc = new byte[40];
        BinaryPrimitives.WriteInt64LittleEndian(v2Trunc.AsSpan(0, 8), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(v2Trunc.AsSpan(24, 4), 200);
        var v2TruncMeta = IFileParser.ParseBytes(v2Trunc);
        Assert.False(v2TruncMeta.IsValid);
        Assert.Equal(2, v2TruncMeta.Version);

        // Negative size
        var negSize = TempTestWorkspace.BuildIFileV2(@"C:\a.txt", -5, DateTimeOffset.UtcNow);
        var negSizeMeta = IFileParser.ParseBytes(negSize);
        Assert.False(negSizeMeta.IsValid);
    }

    [Fact]
    public void ParseFile_HandlesStackBufferPooledLargePathAndOversizedCorruptedFiles()
    {
        using var ws = new TempTestWorkspace();
        var deletedAt = new DateTimeOffset(2026, 3, 10, 14, 20, 0, TimeSpan.Zero);

        // 1. Standard V2 file (<= 1024 bytes, stackalloc path)
        var smallPath = Path.Combine(ws.RootDir, "$ISMALL.txt");
        File.WriteAllBytes(smallPath, TempTestWorkspace.BuildIFileV2(@"C:\Docs\small.txt", 123, deletedAt));
        var smallMeta = IFileParser.ParseFile(smallPath);
        Assert.True(smallMeta.IsValid);
        Assert.Equal(@"C:\Docs\small.txt", smallMeta.OriginalPath);
        Assert.Equal(123, smallMeta.OriginalSizeBytes);

        // 2. Large V2 file (> 1024 bytes, ArrayPool path)
        var longSeg = new string('x', 150);
        var hugeOrigPath = $@"D:\Deep\{longSeg}\{longSeg}\{longSeg}\{longSeg}\{longSeg}\file.bin";
        Assert.True(hugeOrigPath.Length * 2 + 28 > 1024);
        var largePath = Path.Combine(ws.RootDir, "$ILARGE.bin");
        File.WriteAllBytes(largePath, TempTestWorkspace.BuildIFileV2(hugeOrigPath, 999999, deletedAt));
        var largeMeta = IFileParser.ParseFile(largePath);
        Assert.True(largeMeta.IsValid);
        Assert.Equal(2, largeMeta.Version);
        Assert.Equal(hugeOrigPath, largeMeta.OriginalPath);

        // 3. Oversized corrupted file (> 256 KB upper bound) rejected safely without loading full file
        var oversizedPath = Path.Combine(ws.RootDir, "$IOVERSIZED.dat");
        var oversizedBytes = new byte[300 * 1024];
        BinaryPrimitives.WriteInt64LittleEndian(oversizedBytes.AsSpan(0, 8), 2);
        File.WriteAllBytes(oversizedPath, oversizedBytes);
        var oversizedMeta = IFileParser.ParseFile(oversizedPath);
        Assert.False(oversizedMeta.IsValid);
        Assert.Equal(2, oversizedMeta.Version);
        Assert.NotNull(oversizedMeta.ParseError);
    }
}
