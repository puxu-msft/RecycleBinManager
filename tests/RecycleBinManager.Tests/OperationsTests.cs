using System.Text;
using RecycleBinManager.Server.Models;
using RecycleBinManager.Server.Services;
using Xunit;

namespace RecycleBinManager.Tests;

public class OperationsTests
{
    private static (RecycleBinScanner Scanner, RecycleBinOperations Ops) CreateServices(
        string volRoot, string sid = "S-1-5-21-1000-1001")
    {
        var scanner = new RecycleBinScanner(
            new FakeVolumeEnumerator(new VolumeDescriptor
            {
                RootPath = volRoot,
                VolumeLabel = "TestVol",
                FileSystem = "NTFS",
                IsReady = true
            }),
            new FakeSidResolver(new Dictionary<string, string> { [sid] = @"TEST\User" }));
        return (scanner, new RecycleBinOperations(scanner));
    }

    [Fact]
    public void Restore_SupportsPrecheckAndAllThreeConflictStrategiesAndCreatesMissingParent()
    {
        using var ws = new TempTestWorkspace();
        var vol = ws.CreateFakeVolume("VolC");
        var sid = "S-1-5-21-1000-1001";
        var now = DateTimeOffset.UtcNow;

        var origSkip = Path.Combine(ws.RootDir, "RestoreArea", "conflict_skip.txt");
        var origRename = Path.Combine(ws.RootDir, "RestoreArea", "conflict_rename.txt");
        var origOverwrite = Path.Combine(ws.RootDir, "RestoreArea", "conflict_overwrite.txt");
        var origMissingParent = Path.Combine(ws.RootDir, "RestoreArea", "NewSubDir", "Deep", "created.txt");

        Directory.CreateDirectory(Path.Combine(ws.RootDir, "RestoreArea"));
        File.WriteAllText(origSkip, "EXISTING_SKIP");
        File.WriteAllText(origRename, "EXISTING_RENAME");
        File.WriteAllText(origOverwrite, "EXISTING_OLD");

        ws.WriteRecycledFile(vol, sid, "K1.txt", origSkip, "RECYCLED_SKIP"u8.ToArray(), now);
        ws.WriteRecycledFile(vol, sid, "K2.txt", origRename, "RECYCLED_RENAME"u8.ToArray(), now);
        ws.WriteRecycledFile(vol, sid, "K3.txt", origOverwrite, "RECYCLED_NEW"u8.ToArray(), now);
        ws.WriteRecycledFile(vol, sid, "K4.txt", origMissingParent, "RECYCLED_DEEP"u8.ToArray(), now);
        // Orphan $I cannot be restored
        File.WriteAllBytes(Path.Combine(ws.EnsureSidBin(vol, sid), "$IK5.txt"),
            TempTestWorkspace.BuildIFileV2(Path.Combine(ws.RootDir, "RestoreArea", "missing_r.txt"), 10, now));

        var (scanner, ops) = CreateServices(vol, sid);
        var snap = scanner.RefreshAll();

        var idSkip = snap.Items.Single(i => i.RecycleKey == "K1.txt").Id;
        var idRename = snap.Items.Single(i => i.RecycleKey == "K2.txt").Id;
        var idOverwrite = snap.Items.Single(i => i.RecycleKey == "K3.txt").Id;
        var idMissingParent = snap.Items.Single(i => i.RecycleKey == "K4.txt").Id;
        var idOrphanI = snap.Items.Single(i => i.RecycleKey == "K5.txt").Id;

        // Precheck
        var precheck = ops.PrecheckRestore(new RestorePrecheckRequest
        {
            ItemIds = [idSkip, idRename, idOverwrite, idMissingParent, idOrphanI]
        });
        Assert.Equal(4, precheck.RestorableCount);
        Assert.Equal(3, precheck.ConflictCount);
        Assert.Equal(1, precheck.MissingParentCount);
        Assert.Equal(1, precheck.UnrestorableCount);

        // 1. Skip strategy
        var skipRes = ops.RestoreItems(new RestoreRequest { ItemIds = [idSkip], ConflictStrategy = ConflictStrategy.Skip });
        Assert.Equal(1, skipRes.SkippedCount);
        Assert.Equal("EXISTING_SKIP", File.ReadAllText(origSkip));

        // 2. Rename strategy
        var renameRes = ops.RestoreItems(new RestoreRequest { ItemIds = [idRename], ConflictStrategy = ConflictStrategy.Rename });
        Assert.Equal(1, renameRes.SucceededCount);
        Assert.Equal("EXISTING_RENAME", File.ReadAllText(origRename));
        var renamedPath = renameRes.Results[0].OutputPath!;
        Assert.Contains("conflict_rename (1).txt", renamedPath);
        Assert.Equal("RECYCLED_RENAME", File.ReadAllText(renamedPath));

        // 3. Overwrite strategy + missing parent creation
        var overwriteRes = ops.RestoreItems(new RestoreRequest
        {
            ItemIds = [idOverwrite, idMissingParent],
            ConflictStrategy = ConflictStrategy.Overwrite
        });
        Assert.Equal(2, overwriteRes.SucceededCount);
        Assert.Equal("RECYCLED_NEW", File.ReadAllText(origOverwrite));
        Assert.Equal("RECYCLED_DEEP", File.ReadAllText(origMissingParent));

        // Verify restored items were removed from cache and $I deleted
        var afterSnap = scanner.GetOrScanSnapshot();
        Assert.DoesNotContain(afterSnap.Items, i => i.Id == idRename || i.Id == idOverwrite || i.Id == idMissingParent);
        Assert.False(File.Exists(Path.Combine(ws.EnsureSidBin(vol, sid), "$IK3.txt")));
    }

    [Fact]
    public void Extract_SupportsPreserveStructureFlatAndOptionalDeleteAfter()
    {
        using var ws = new TempTestWorkspace();
        var vol = ws.CreateFakeVolume("VolC");
        var sid = "S-1-5-21-1000-1001";
        var now = DateTimeOffset.UtcNow;

        ws.WriteRecycledFile(vol, sid, "EX1.txt", @"D:\Work\Reports\q1.txt", "Q1_CONTENT"u8.ToArray(), now);
        File.WriteAllBytes(Path.Combine(ws.EnsureSidBin(vol, sid), "$RORP9.txt"), "ORPHAN_R_DATA"u8.ToArray());

        var (scanner, ops) = CreateServices(vol, sid);
        var snap = scanner.RefreshAll();
        var idNormal = snap.Items.Single(i => i.RecycleKey == "EX1.txt").Id;
        var idOrphanR = snap.Items.Single(i => i.RecycleKey == "ORP9.txt").Id;

        var outPreserve = Path.Combine(ws.RootDir, "ExtractPreserve");
        var res1 = ops.ExtractItems(new ExtractRequest
        {
            ItemIds = [idNormal, idOrphanR],
            TargetDirectory = outPreserve,
            Mode = ExtractMode.PreserveStructure,
            ConflictStrategy = ConflictStrategy.Rename,
            DeleteAfterExtract = false
        });
        Assert.Equal(2, res1.SucceededCount);
        Assert.Equal("Q1_CONTENT", File.ReadAllText(Path.Combine(outPreserve, "D", "Work", "Reports", "q1.txt")));
        Assert.Equal("ORPHAN_R_DATA", File.ReadAllText(res1.Results[1].OutputPath!));
        // Original still in recycle bin
        Assert.Equal(2, scanner.GetOrScanSnapshot().Items.Count);

        var outFlat = Path.Combine(ws.RootDir, "ExtractFlat");
        var res2 = ops.ExtractItems(new ExtractRequest
        {
            ItemIds = [idNormal],
            TargetDirectory = outFlat,
            Mode = ExtractMode.Flat,
            ConflictStrategy = ConflictStrategy.Overwrite,
            DeleteAfterExtract = true
        });
        Assert.Equal(1, res2.SucceededCount);
        Assert.Equal("Q1_CONTENT", File.ReadAllText(Path.Combine(outFlat, "q1.txt")));
        // Removed from recycle bin after extract
        Assert.Single(scanner.GetOrScanSnapshot().Items);
    }

    [Fact]
    public void PermanentDelete_DoesNotFollowNtfsJunctionIntoExternalDirectory()
    {
        using var ws = new TempTestWorkspace();
        var vol = ws.CreateFakeVolume("VolC");
        var sid = "S-1-5-21-1000-1001";
        var now = DateTimeOffset.UtcNow;

        // External sentinel directory OUTSIDE $Recycle.Bin
        var externalDir = Path.Combine(ws.RootDir, "ExternalProtected");
        Directory.CreateDirectory(externalDir);
        var sentinelFile = Path.Combine(externalDir, "do_not_delete.txt");
        File.WriteAllText(sentinelFile, "SAFE_SENTINEL");

        // Recycled directory containing a normal file AND a junction pointing to externalDir
        var rDir = ws.WriteRecycledDirectory(vol, sid, "JUNC1", @"C:\Temp\LinkedFolder", 1024, now);
        File.WriteAllText(Path.Combine(rDir, "inner.txt"), "delete me");
        var junctionPath = Path.Combine(rDir, "link_to_external");
        TempTestWorkspace.CreateJunction(junctionPath, externalDir);

        var (scanner, ops) = CreateServices(vol, sid);
        var snap = scanner.RefreshAll();
        var item = snap.Items.Single(i => i.RecycleKey == "JUNC1");

        // Verify directory browsing also blocks entering the junction
        Assert.Throws<RecycleBinSecurityException>(() => ops.BrowseDirectory(item.Id, "link_to_external"));
        Assert.Throws<RecycleBinSecurityException>(() => ops.BrowseDirectory(item.Id, "../other"));

        // Permanent delete
        var delRes = ops.PermanentDeleteItems(new DeleteRequest { ItemIds = [item.Id] });
        Assert.Equal(1, delRes.SucceededCount);
        Assert.False(Directory.Exists(rDir));
        Assert.False(File.Exists(item.IFilePath!));

        // CRITICAL: External directory and sentinel file MUST remain completely untouched!
        Assert.True(Directory.Exists(externalDir));
        Assert.True(File.Exists(sentinelFile));
        Assert.Equal("SAFE_SENTINEL", File.ReadAllText(sentinelFile));
    }

    [Fact]
    public void Preview_HandlesTextBinaryPngAndTreatsSvgAsPlainTextOnly()
    {
        using var ws = new TempTestWorkspace();
        var vol = ws.CreateFakeVolume("VolC");
        var sid = "S-1-5-21-1000-1001";
        var now = DateTimeOffset.UtcNow;

        ws.WriteRecycledFile(vol, sid, "P1.svg", @"C:\Web\icon.svg", "<svg><script>alert(1)</script></svg>"u8.ToArray(), now);
        ws.WriteRecycledFile(vol, sid, "P2.png", @"C:\Img\pic.png", new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, now);
        ws.WriteRecycledFile(vol, sid, "P3.bin", @"C:\Bin\app.bin", new byte[] { 0x00, 0x01, 0x02, 0x00, 0xFF }, now);

        var (scanner, ops) = CreateServices(vol, sid);
        var snap = scanner.RefreshAll();

        var svgItem = snap.Items.Single(i => i.RecycleKey == "P1.svg");
        var svgPreview = ops.PreviewFile(svgItem.Id, null);
        Assert.Equal("text", svgPreview.Kind);
        Assert.Contains("<svg>", svgPreview.Content);
        // Raw image endpoint MUST reject SVG
        Assert.Throws<RecycleBinSecurityException>(() => ops.ResolveSafeImageStream(svgItem.Id, null));

        var pngItem = snap.Items.Single(i => i.RecycleKey == "P2.png");
        var pngPreview = ops.PreviewFile(pngItem.Id, null);
        Assert.Equal("image", pngPreview.Kind);
        Assert.Equal("image/png", pngPreview.MimeType);
        var (_, mime) = ops.ResolveSafeImageStream(pngItem.Id, null);
        Assert.Equal("image/png", mime);

        var binItem = snap.Items.Single(i => i.RecycleKey == "P3.bin");
        var binPreview = ops.PreviewFile(binItem.Id, null);
        Assert.Equal("binary", binPreview.Kind);
    }

    [Fact]
    public void PathSafety_RejectsTraversalOutsideRecycleBin()
    {
        Assert.True(PathSafety.IsInsideVolumeRecycleBin(@"C:\$Recycle.Bin\S-1-5-21-1\$R123.txt", @"C:\"));
        Assert.False(PathSafety.IsInsideVolumeRecycleBin(@"C:\$Recycle.Bin\..\Windows\System32\cmd.exe", @"C:\"));
        Assert.False(PathSafety.IsInsideVolumeRecycleBin(@"D:\$Recycle.Bin\S-1-5-21-1\$R123.txt", @"C:\"));
        Assert.False(PathSafety.IsInsideVolumeRecycleBin(@"C:\$Recycle.Bin", @"C:\"));
    }
}
