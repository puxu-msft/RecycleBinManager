using System.Text;
using RecycleBinManager.Server.Models;
using RecycleBinManager.Server.Services;
using Xunit;

namespace RecycleBinManager.Tests;

public class ScannerAndQueryTests
{
    [Fact]
    public void Scanner_PairsAllNativeStatesAndIgnoresDesktopIni()
    {
        using var ws = new TempTestWorkspace();
        var volC = ws.CreateFakeVolume("VolC");
        var volD = ws.CreateFakeVolume("VolD");

        var sidAlice = "S-1-5-21-1000-1001";
        var sidOrphan = "S-1-5-21-9999-5555";
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

        // 1. Normal v2 file
        ws.WriteRecycledFile(volC, sidAlice, "AAA111.txt", @"C:\Docs\notes.txt", "hello world"u8.ToArray(), now.AddDays(-2), iVersion: 2);
        // 2. Normal v1 directory
        var rDir = ws.WriteRecycledDirectory(volC, sidAlice, "BBB222", @"C:\Projects\OldApp", 500_000, now.AddDays(-10), iVersion: 1);
        File.WriteAllText(Path.Combine(rDir, "readme.md"), "inside dir");
        // 3. Orphan $I (missing $R)
        var sidDirC = ws.EnsureSidBin(volC, sidAlice);
        File.WriteAllBytes(Path.Combine(sidDirC, "$IORPH1.log"), TempTestWorkspace.BuildIFileV2(@"C:\Logs\missing.log", 2048, now.AddDays(-5)));
        // 4. Orphan $R (missing $I)
        File.WriteAllBytes(Path.Combine(sidDirC, "$RORPH2.bin"), new byte[1234]);
        // 5. Corrupted $I (paired with $R)
        File.WriteAllBytes(Path.Combine(sidDirC, "$IBAD01.dat"), new byte[] { 9, 9, 9, 9, 0, 0 });
        File.WriteAllBytes(Path.Combine(sidDirC, "$RBAD01.dat"), new byte[321]);
        // 6. desktop.ini should be ignored
        File.WriteAllText(Path.Combine(sidDirC, "desktop.ini"), "[.ShellClassInfo]");
        // 7. Second volume + unresolved SID
        ws.WriteRecycledFile(volD, sidOrphan, "CCC333.zip", @"D:\Backups\archive_2025.zip", new byte[10_000], now.AddDays(-40), iVersion: 2);

        var scanner = new RecycleBinScanner(
            new FakeVolumeEnumerator(
                new VolumeDescriptor { RootPath = volC, VolumeLabel = "System", FileSystem = "NTFS", IsReady = true, TotalSizeBytes = 100_000_000 },
                new VolumeDescriptor { RootPath = volD, VolumeLabel = "Data", FileSystem = "ReFS", IsReady = true, TotalSizeBytes = 200_000_000 }),
            new FakeSidResolver(new Dictionary<string, string> { [sidAlice] = @"CORP\Alice" }));

        var snap = scanner.RefreshAll();

        Assert.Equal(2, snap.Volumes.Count);
        Assert.Equal(2, snap.UserBins.Count);
        Assert.Equal(6, snap.Items.Count);

        var normalFile = snap.Items.Single(i => i.RecycleKey == "AAA111.txt");
        Assert.Equal(ItemHealthStatus.Normal, normalFile.HealthStatus);
        Assert.Equal(EntryType.File, normalFile.EntryType);
        Assert.Equal(2, normalFile.IFileVersion);
        Assert.Equal(".txt", normalFile.Extension);
        Assert.Equal(@"CORP\Alice", normalFile.AccountName);
        Assert.True(normalFile.IsSidResolved);

        var normalDir = snap.Items.Single(i => i.RecycleKey == "BBB222");
        Assert.Equal(ItemHealthStatus.Normal, normalDir.HealthStatus);
        Assert.Equal(EntryType.Directory, normalDir.EntryType);
        Assert.Equal(1, normalDir.IFileVersion);
        Assert.Equal(500_000, normalDir.SizeBytes);

        var orphanI = snap.Items.Single(i => i.RecycleKey == "ORPH1.log");
        Assert.Equal(ItemHealthStatus.OrphanI, orphanI.HealthStatus);
        Assert.True(orphanI.HasIFile);
        Assert.False(orphanI.HasRFile);

        var orphanR = snap.Items.Single(i => i.RecycleKey == "ORPH2.bin");
        Assert.Equal(ItemHealthStatus.OrphanR, orphanR.HealthStatus);
        Assert.False(orphanR.HasIFile);
        Assert.True(orphanR.HasRFile);
        Assert.Equal(1234, orphanR.SizeBytes);

        var corrupted = snap.Items.Single(i => i.RecycleKey == "BAD01.dat");
        Assert.Equal(ItemHealthStatus.CorruptedI, corrupted.HealthStatus);
        Assert.True(corrupted.HasIFile);
        Assert.True(corrupted.HasRFile);
        Assert.False(corrupted.NativeMetadata!.IsValid);

        var volDItem = snap.Items.Single(i => i.RecycleKey == "CCC333.zip");
        Assert.Equal("ReFS", volDItem.FileSystem);
        Assert.False(volDItem.IsSidResolved);
        Assert.Null(volDItem.AccountName);

        // Test multi-condition filtering with Regex
        var regexResult = ItemQueryEngine.FilterAndSort(
            snap.Items,
            new ItemFilter
            {
                Search = @"archive_\d{4}\.zip$",
                UseRegex = true,
                FileSystems = ["ReFS"]
            },
            null,
            now);
        Assert.Single(regexResult);
        Assert.Equal("CCC333.zip", regexResult[0].RecycleKey);

        // Test invalid regex yields friendly QueryValidationException
        Assert.Throws<QueryValidationException>(() =>
            ItemQueryEngine.FilterAndSort(snap.Items, new ItemFilter { Search = "[unclosed(", UseRegex = true }, null, now));

        // Test excludeExtensions + entryType + multi-level sort (healthStatus asc, size desc)
        var multiSort = ItemQueryEngine.FilterAndSort(
            snap.Items,
            new ItemFilter { ExcludeExtensions = [".log"] },
            [
                new SortCriterion { Field = "healthStatus", Direction = "asc" },
                new SortCriterion { Field = "size", Direction = "desc" }
            ],
            now);

        Assert.Equal(5, multiSort.Count);
        Assert.Equal("BBB222", multiSort[0].RecycleKey); // Normal, 500_000
        Assert.Equal("CCC333.zip", multiSort[1].RecycleKey); // Normal, 10_000
        Assert.Equal("AAA111.txt", multiSort[2].RecycleKey); // Normal, 11

        // Test stats
        var stats = ItemQueryEngine.ComputeStats(snap.Items, nowUtc: now);
        Assert.Equal(6, stats.TotalItems);
        Assert.Equal(3, stats.NormalCount);
        Assert.Equal(1, stats.OrphanICount);
        Assert.Equal(1, stats.OrphanRCount);
        Assert.Equal(1, stats.CorruptedICount);
        Assert.Equal(2, stats.ByVolume.Count);
        Assert.Equal(2, stats.ByUser.Count);
    }
}
