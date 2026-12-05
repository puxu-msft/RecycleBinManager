using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RecycleBinManager.Server.Models;
using RecycleBinManager.Server.Services;
using Xunit;

namespace RecycleBinManager.Tests;

public class AuditLogTests
{
    private static readonly JsonSerializerOptions ApiJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private static (RecycleBinScanner Scanner, RecycleBinOperations Ops, AuditLogStore AuditStore) CreateAuditedServices(
        string volRoot,
        string auditDir,
        string sid = "S-1-5-21-1000-1001",
        INativeFileMetadataProvider? metadataProvider = null,
        AuditStoreOptions? optionsOverride = null)
    {
        var scanner = new RecycleBinScanner(
            new FakeVolumeEnumerator(new VolumeDescriptor
            {
                RootPath = volRoot,
                VolumeLabel = "TestVol",
                FileSystem = "NTFS",
                IsReady = true
            }),
            new FakeSidResolver(new Dictionary<string, string> { [sid] = @"TESTPC\Alice" }));

        var auditStore = new AuditLogStore(optionsOverride ?? new AuditStoreOptions
        {
            RootDirectory = auditDir,
            AutoFlushIntervalMs = 0
        });

        var ops = new RecycleBinOperations(scanner, auditStore, metadataProvider);
        return (scanner, ops, auditStore);
    }

    [Fact]
    public void PermanentDelete_SingleFileMultiLevelDirectoryAndReparsePoint_CapturesFullMetadataBeforeDeleteWithoutSavingContent()
    {
        using var ws = new TempTestWorkspace();
        var vol = ws.CreateFakeVolume("VolC");
        var auditDir = Path.Combine(ws.RootDir, "audit");
        var sid = "S-1-5-21-1000-1001";
        var deletedAt = new DateTimeOffset(2026, 6, 15, 10, 30, 0, TimeSpan.Zero);

        const string secretSentinel = "TOP_SECRET_FILE_CONTENT_NEVER_STORE_998877";

        // 1. Single recycled file
        ws.WriteRecycledFile(
            vol,
            sid,
            "SINGLE1.txt",
            @"C:\Users\Alice\Work\notes.txt",
            Encoding.UTF8.GetBytes(secretSentinel + "_single"),
            deletedAt);

        // 2. External protected directory (target of junction)
        var externalDir = Path.Combine(ws.RootDir, "ExternalSafe");
        Directory.CreateDirectory(externalDir);
        var externalFile = Path.Combine(externalDir, "must_stay.txt");
        File.WriteAllText(externalFile, "DO_NOT_TRAVERSE_OR_DELETE");

        // 3. Multi-level recycled directory containing nested files + NTFS junction
        var rDir = ws.WriteRecycledDirectory(vol, sid, "DIR1", @"C:\Users\Alice\Work\ProjectA", 4096, deletedAt);
        Directory.CreateDirectory(Path.Combine(rDir, "src", "utils"));
        Directory.CreateDirectory(Path.Combine(rDir, "docs"));
        File.WriteAllText(Path.Combine(rDir, "src", "main.cs"), secretSentinel + "_main");
        File.WriteAllText(Path.Combine(rDir, "src", "utils", "helper.cs"), secretSentinel + "_helper");
        File.WriteAllText(Path.Combine(rDir, "docs", "readme.md"), "readme_body");
        File.SetAttributes(Path.Combine(rDir, "docs", "readme.md"), FileAttributes.ReadOnly | FileAttributes.Archive);
        TempTestWorkspace.CreateJunction(Path.Combine(rDir, "external_link"), externalDir);

        var (scanner, ops, auditStore) = CreateAuditedServices(vol, auditDir, sid);
        using (auditStore)
        {
            var snap = scanner.RefreshAll();
            var singleItem = snap.Items.Single(i => i.RecycleKey == "SINGLE1.txt");
            var dirItem = snap.Items.Single(i => i.RecycleKey == "DIR1");

            var delResp = ops.PermanentDeleteItems(new DeleteRequest { ItemIds = [singleItem.Id, dirItem.Id] });

            Assert.Equal(2, delResp.SucceededCount);
            Assert.NotNull(delResp.AuditId);
            Assert.False(Directory.Exists(rDir));
            Assert.False(File.Exists(singleItem.RFilePath!));

            // External junction target MUST remain completely untouched
            Assert.True(File.Exists(externalFile));
            Assert.Equal("DO_NOT_TRAVERSE_OR_DELETE", File.ReadAllText(externalFile));

            // Inspect persisted audit detail
            var detail = auditStore.GetDetail(delResp.AuditId!);
            Assert.NotNull(detail);
            Assert.Equal(AuditPolicies.MetadataOnlyNoContentRead, detail!.Summary.MetadataPolicy);
            Assert.Equal(AuditOperationType.Delete, detail.Summary.OperationType);
            Assert.Equal(AuditRecordStatus.Succeeded, detail.Summary.Status);
            Assert.Equal(2, detail.Summary.RequestedCount);
            Assert.Equal(2, detail.Summary.SucceededCount);
            Assert.Equal(4, detail.Summary.TotalFileCount); // notes.txt, main.cs, helper.cs, readme.md
            Assert.Equal(4, detail.Summary.TotalDirectoryCount); // ProjectA, src, utils, docs
            Assert.Equal(1, detail.Summary.TotalReparsePointCount); // external_link

            // Verify prefix compression: single shared root prefix "C:\Users\Alice\Work"
            Assert.Single(detail.Roots);
            var sharedRoot = detail.Roots[0];
            Assert.Equal(AuditNodeKind.Prefix, sharedRoot.NodeKind);
            Assert.Equal(@"C:\Users\Alice\Work", sharedRoot.Name);

            // Verify flattened full logical paths & metadata
            var rows = AuditTreeBuilder.FlattenTree(new AuditRecordDetail { Summary = detail.Summary, Roots = detail.Roots });
            var byPath = rows.ToDictionary(r => r.FullLogicalPath, StringComparer.OrdinalIgnoreCase);

            Assert.True(byPath.ContainsKey(@"C:\Users\Alice\Work\notes.txt"));
            Assert.True(byPath.ContainsKey(@"C:\Users\Alice\Work\ProjectA"));
            Assert.True(byPath.ContainsKey(@"C:\Users\Alice\Work\ProjectA\src\main.cs"));
            Assert.True(byPath.ContainsKey(@"C:\Users\Alice\Work\ProjectA\src\utils\helper.cs"));
            Assert.True(byPath.ContainsKey(@"C:\Users\Alice\Work\ProjectA\docs\readme.md"));
            Assert.True(byPath.ContainsKey(@"C:\Users\Alice\Work\ProjectA\external_link"));
            // Must NOT have traversed into external_link!
            Assert.DoesNotContain(rows, r => r.FullLogicalPath.Contains("must_stay.txt", StringComparison.OrdinalIgnoreCase));

            var singleRow = byPath[@"C:\Users\Alice\Work\notes.txt"];
            Assert.True(singleRow.IsOperationTarget);
            Assert.Equal("succeeded", singleRow.ResultStatus);
            Assert.Equal(Encoding.UTF8.GetByteCount(secretSentinel + "_single"), singleRow.SizeBytes);
            Assert.Equal(deletedAt, singleRow.DeletedAtUtc);
            Assert.Equal(sid, singleRow.Sid);
            Assert.Equal(@"TESTPC\Alice", singleRow.AccountName);
            Assert.Equal("SINGLE1.txt", singleRow.RecycleKey);
            Assert.Equal(2, singleRow.IFileVersion);
            Assert.Equal(ItemHealthStatus.Normal, singleRow.HealthStatus);
            Assert.NotNull(singleRow.CreatedAtUtc);
            Assert.NotNull(singleRow.LastWriteAtUtc);
            Assert.NotNull(singleRow.LastAccessAtUtc);
            Assert.NotNull(singleRow.NativeIdentity);
            Assert.False(string.IsNullOrWhiteSpace(singleRow.NativeIdentity!.FileId));
            Assert.False(string.IsNullOrWhiteSpace(singleRow.NativeIdentity.VolumeSerialNumber));

            var readmeRow = byPath[@"C:\Users\Alice\Work\ProjectA\docs\readme.md"];
            Assert.False(readmeRow.IsOperationTarget);
            Assert.Contains("ReadOnly", readmeRow.Attributes ?? "");
            Assert.NotNull(readmeRow.NativeIdentity);

            var linkRow = byPath[@"C:\Users\Alice\Work\ProjectA\external_link"];
            Assert.Equal(AuditNodeKind.ReparsePoint, linkRow.NodeKind);
            Assert.True(linkRow.IsReparsePoint);

            var dirRow = byPath[@"C:\Users\Alice\Work\ProjectA"];
            Assert.Equal(3, dirRow.DescendantFileCount);
            Assert.Equal(3, dirRow.DescendantDirectoryCount);
            Assert.Equal(1, dirRow.DescendantReparsePointCount);

            // Verify ZERO file content was stored anywhere on disk (JSONL index or decompressed tree JSON)
            var indexFiles = Directory.GetFiles(Path.Combine(auditDir, "index"), "*.jsonl");
            Assert.Single(indexFiles);
            Assert.DoesNotContain(secretSentinel, File.ReadAllText(indexFiles[0]));

            var gzPath = Path.Combine(auditDir, detail.Summary.DetailFile!.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(gzPath));
            using var fs = File.OpenRead(gzPath);
            using var gz = new GZipStream(fs, CompressionMode.Decompress);
            using var sr = new StreamReader(gz, Encoding.UTF8);
            var rawJson = sr.ReadToEnd();
            Assert.DoesNotContain(secretSentinel, rawJson);
            Assert.DoesNotContain("readme_body", rawJson);
        }
    }

    [Fact]
    public void MetadataProvider_CollectsFileIdWithoutReadingFileContent_EvenUnderExclusiveFileShareNoneLock()
    {
        using var ws = new TempTestWorkspace();
        var filePath = Path.Combine(ws.RootDir, "exclusive_locked.dat");
        File.WriteAllBytes(filePath, new byte[1234]);

        var provider = new WindowsNativeFileMetadataProvider();

        // Hold an exclusive FileShare.None lock: any attempt to open with FileAccess.Read / FILE_READ_DATA throws IOException.
        using (var exclusiveLock = new FileStream(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Throws<IOException>(() => File.ReadAllBytes(filePath));

            // Metadata-only Win32 CreateFileW(dwDesiredAccess: 0) succeeds without touching content!
            var meta = provider.CollectMetadata(filePath);
            Assert.True(meta.Exists);
            Assert.False(meta.IsDirectory);
            Assert.False(meta.IsReparsePoint);
            Assert.Equal(1234, meta.SizeBytes);
            Assert.NotNull(meta.CreatedAtUtc);
            Assert.NotNull(meta.LastWriteAtUtc);
            Assert.NotNull(meta.Attributes);
            Assert.NotNull(meta.NativeIdentity);
            Assert.True(meta.NativeIdentity!.Kind is "file_id_128" or "file_index_64");
            Assert.False(string.IsNullOrWhiteSpace(meta.NativeIdentity.FileId));
            Assert.False(string.IsNullOrWhiteSpace(meta.NativeIdentity.VolumeSerialNumber));
        }

        // Graceful degradation on missing file
        var missingMeta = provider.CollectMetadata(Path.Combine(ws.RootDir, "does_not_exist.dat"));
        Assert.False(missingMeta.Exists);
        Assert.Null(missingMeta.NativeIdentity);
    }

    private sealed class DegradedMetadataProvider : INativeFileMetadataProvider
    {
        public NativeEntryMetadata CollectMetadata(string path) => new()
        {
            Exists = true,
            IsDirectory = false,
            SizeBytes = 10,
            NativeIdentity = null,
            Error = "Simulated Win32 FileId unavailable"
        };
    }

    [Fact]
    public void RestoreAndExtractAndElevate_RecordCompleteAuditsAndGracefullyDegradeWhenFileIdUnavailable()
    {
        using var ws = new TempTestWorkspace();
        var vol = ws.CreateFakeVolume("VolD");
        var auditDir = Path.Combine(ws.RootDir, "audit");
        var sid = "S-1-5-21-1000-2002";
        var now = DateTimeOffset.UtcNow;

        var restoreDir = Path.Combine(ws.RootDir, "RestoreDest");
        Directory.CreateDirectory(restoreDir);
        var existingPath = Path.Combine(restoreDir, "skip_me.txt");
        File.WriteAllText(existingPath, "EXISTING");

        var okRestorePath = Path.Combine(restoreDir, "restored.txt");
        ws.WriteRecycledFile(vol, sid, "R1.txt", existingPath, "REC_SKIP"u8.ToArray(), now);
        ws.WriteRecycledFile(vol, sid, "R2.txt", okRestorePath, "REC_OK"u8.ToArray(), now);

        var extractDirNode = ws.WriteRecycledDirectory(vol, sid, "EXTDIR", @"D:\Archive\Photos", 2048, now);
        File.WriteAllText(Path.Combine(extractDirNode, "p1.jpg"), "fake_jpg_1");
        File.WriteAllText(Path.Combine(extractDirNode, "p2.jpg"), "fake_jpg_2");

        var (scanner, ops, auditStore) = CreateAuditedServices(vol, auditDir, sid, new DegradedMetadataProvider());
        using (auditStore)
        {
            var snap = scanner.RefreshAll();
            var idSkip = snap.Items.Single(i => i.RecycleKey == "R1.txt").Id;
            var idOk = snap.Items.Single(i => i.RecycleKey == "R2.txt").Id;
            var idExt = snap.Items.Single(i => i.RecycleKey == "EXTDIR").Id;

            // 1. Restore (mixed succeeded + skipped, degraded FileId = null does not block operation)
            var restoreResp = ops.RestoreItems(new RestoreRequest
            {
                ItemIds = [idSkip, idOk],
                ConflictStrategy = ConflictStrategy.Skip
            });
            Assert.Equal(1, restoreResp.SucceededCount);
            Assert.Equal(1, restoreResp.SkippedCount);
            Assert.NotNull(restoreResp.AuditId);

            var restoreAudit = auditStore.GetDetail(restoreResp.AuditId!);
            Assert.NotNull(restoreAudit);
            Assert.Equal(AuditOperationType.Restore, restoreAudit!.Summary.OperationType);
            Assert.Equal(AuditRecordStatus.Partial, restoreAudit.Summary.Status);
            Assert.Equal(ConflictStrategy.Skip, restoreAudit.Summary.RequestParameters?.ConflictStrategy);

            var restoreRows = AuditTreeBuilder.FlattenTree(new AuditRecordDetail { Summary = restoreAudit.Summary, Roots = restoreAudit.Roots });
            Assert.Contains(restoreRows, r => r.RecycleKey == "R2.txt" && r.ResultStatus == "succeeded" && r.OutputPath == okRestorePath && r.NativeIdentity is null);
            Assert.Contains(restoreRows, r => r.RecycleKey == "R1.txt" && r.ResultStatus == "skipped");

            // 2. Extract with DeleteAfterExtract = true (using real Windows metadata provider)
            var realOps = new RecycleBinOperations(scanner, auditStore);
            var extractOut = Path.Combine(ws.RootDir, "ExtractOut");
            var extractResp = realOps.ExtractItems(new ExtractRequest
            {
                ItemIds = [idExt],
                TargetDirectory = extractOut,
                Mode = ExtractMode.PreserveStructure,
                ConflictStrategy = ConflictStrategy.Rename,
                DeleteAfterExtract = true
            });
            Assert.Equal(1, extractResp.SucceededCount);
            Assert.False(Directory.Exists(extractDirNode)); // Deleted after extract
            Assert.NotNull(extractResp.AuditId);

            var extractAudit = auditStore.GetDetail(extractResp.AuditId!);
            Assert.NotNull(extractAudit);
            Assert.Equal(AuditOperationType.Extract, extractAudit!.Summary.OperationType);
            Assert.Equal(true, extractAudit.Summary.RequestParameters?.DeleteAfterExtract);
            Assert.Equal(ExtractMode.PreserveStructure, extractAudit.Summary.RequestParameters?.ExtractMode);
            Assert.Equal(extractOut, extractAudit.Summary.RequestParameters?.TargetDirectory);
            // Both child files were captured BEFORE DeleteAfterExtract removed the directory
            Assert.Equal(2, extractAudit.Summary.TotalFileCount);

            // 3. Elevation audits (accepted + already-admin rejected + unsupervised rejected)
            var cliSup = CliOptions.Parse(["--worker", "--supervised", "--control-token", "tok"]);
            var stdCoord = new WorkerLifecycleCoordinator(cliSup, new FakeSidResolver(isAdmin: false), auditStore);
            var elevAccepted = stdCoord.TryRequestElevateRestart(() => { }, delayMs: 0);
            Assert.True(elevAccepted.Accepted);
            Assert.NotNull(elevAccepted.AuditId);

            var adminCoord = new WorkerLifecycleCoordinator(cliSup, new FakeSidResolver(isAdmin: true), auditStore);
            var elevRejectedAdmin = adminCoord.TryRequestElevateRestart(() => { }, delayMs: 0);
            Assert.False(elevRejectedAdmin.Accepted);
            Assert.NotNull(elevRejectedAdmin.AuditId);

            var unsupCoord = new WorkerLifecycleCoordinator(CliOptions.Parse(["--worker"]), new FakeSidResolver(isAdmin: false), auditStore);
            var elevRejectedUnsup = unsupCoord.TryRequestElevateRestart(() => { }, delayMs: 0);
            Assert.False(elevRejectedUnsup.Accepted);
            Assert.NotNull(elevRejectedUnsup.AuditId);

            var elevQuery = auditStore.Query(new AuditQueryRequest { OperationTypes = [AuditOperationType.Elevate] });
            Assert.Equal(3, elevQuery.TotalCount);
            Assert.Contains(elevQuery.Items, s => s.AuditId == elevAccepted.AuditId && s.Status == AuditRecordStatus.Accepted && s.RequestParameters?.HttpStatusCode == 202);
            Assert.Contains(elevQuery.Items, s => s.AuditId == elevRejectedAdmin.AuditId && s.Status == AuditRecordStatus.Rejected && s.RequestParameters?.HttpStatusCode == 400);
            Assert.Contains(elevQuery.Items, s => s.AuditId == elevRejectedUnsup.AuditId && s.Status == AuditRecordStatus.Rejected && s.RequestParameters?.HttpStatusCode == 409);
        }
    }

    [Fact]
    public void PrefixCompression_DeduplicatesSharedPrefixesHandlesDuplicatesUncAndMissingPathsLosslessly()
    {
        using var ws = new TempTestWorkspace();
        var auditDir = Path.Combine(ws.RootDir, "audit");
        const string sharedDeepPrefix = @"C:\Users\Alice\Documents\Enterprise\2026\QuarterlyReports";

        var targets = new List<CapturedAuditTarget>();
        for (int i = 0; i < 20; i++)
        {
            var path = $@"{sharedDeepPrefix}\report_{i:D2}.pdf";
            targets.Add(new CapturedAuditTarget
            {
                ItemId = $"id_{i}",
                OriginalPath = path,
                VolumeRoot = @"C:\",
                Sid = "S-1-5-21-1",
                Node = new AuditTreeNode
                {
                    Name = $"report_{i:D2}.pdf",
                    NodeKind = AuditNodeKind.File,
                    IsOperationTarget = true,
                    SizeBytes = 1000 + i,
                    ItemId = $"id_{i}",
                    RecycleKey = $"K{i:D2}.pdf",
                    ResultStatus = "succeeded"
                }
            });
        }

        // Duplicate original path (different recycleKey)
        targets.Add(new CapturedAuditTarget
        {
            ItemId = "id_dup",
            OriginalPath = $@"{sharedDeepPrefix}\report_00.pdf",
            VolumeRoot = @"C:\",
            Sid = "S-1-5-21-1",
            Node = new AuditTreeNode
            {
                Name = "report_00.pdf",
                NodeKind = AuditNodeKind.File,
                IsOperationTarget = true,
                SizeBytes = 5555,
                ItemId = "id_dup",
                RecycleKey = "KDUP.pdf",
                ResultStatus = "succeeded"
            }
        });

        // UNC path
        targets.Add(new CapturedAuditTarget
        {
            ItemId = "id_unc",
            OriginalPath = @"\\fileserver\share\team\roadmap.docx",
            VolumeRoot = @"C:\",
            Sid = "S-1-5-21-1",
            Node = new AuditTreeNode
            {
                Name = "roadmap.docx",
                NodeKind = AuditNodeKind.File,
                IsOperationTarget = true,
                SizeBytes = 8192,
                ItemId = "id_unc",
                RecycleKey = "KUNC.docx",
                ResultStatus = "succeeded"
            }
        });

        // Missing original path (orphan $R)
        targets.Add(new CapturedAuditTarget
        {
            ItemId = "id_orphan",
            OriginalPath = "",
            VolumeRoot = @"C:\",
            Sid = "S-1-5-21-1",
            Node = new AuditTreeNode
            {
                Name = "$RORPHAN.bin",
                NodeKind = AuditNodeKind.File,
                IsOperationTarget = true,
                SizeBytes = 256,
                ItemId = "id_orphan",
                RecycleKey = "ORPHAN.bin",
                ResultStatus = "succeeded"
            }
        });

        var roots = AuditTreeBuilder.BuildPrefixCompressedRoots(targets);
        var stats = AuditTreeBuilder.ComputeTreeStats(roots);
        Assert.Equal(23, stats.Files);

        var now = DateTimeOffset.UtcNow;
        var summary = new AuditRecordSummary
        {
            AuditId = AuditLogStore.GenerateAuditId(now),
            OperationType = AuditOperationType.Delete,
            Status = AuditRecordStatus.Succeeded,
            StartedAtUtc = now,
            CompletedAtUtc = now,
            ActorUser = @"TESTPC\Alice",
            RequestedCount = 23,
            SucceededCount = 23,
            TotalNodeCount = stats.TotalNodes,
            TotalFileCount = stats.Files,
            TotalSizeBytes = stats.TotalSizeBytes
        };

        using var store = new AuditLogStore(new AuditStoreOptions { RootDirectory = auditDir, AutoFlushIntervalMs = 0 });
        store.Record(new AuditRecordDetail { Summary = summary, Roots = roots }, flushImmediately: true);

        var loaded = store.GetDetail(summary.AuditId);
        Assert.NotNull(loaded);
        Assert.True(loaded!.Summary.CompressedBytes > 0);
        Assert.True(loaded.Summary.CompressedBytes < loaded.Summary.UncompressedBytes);

        // Verify raw serialized tree JSON stores the shared prefix only ONCE (not 21 times!)
        var jsonBytes = store.ExportJson(summary.AuditId)!;
        var jsonText = Encoding.UTF8.GetString(jsonBytes);
        int occurrences = CountOccurrences(jsonText, "QuarterlyReports");
        Assert.Equal(1, occurrences);

        // Verify lossless path reconstruction for all 23 entries (including duplicate, UNC, orphan)
        var flattened = AuditTreeBuilder.FlattenTree(new AuditRecordDetail { Summary = loaded.Summary, Roots = loaded.Roots });
        Assert.Equal(23, flattened.Count);
        Assert.Equal(2, flattened.Count(r => r.FullLogicalPath.Equals($@"{sharedDeepPrefix}\report_00.pdf", StringComparison.OrdinalIgnoreCase)));
        Assert.Contains(flattened, r => r.FullLogicalPath == @"\\fileserver\share\team\roadmap.docx");
        Assert.Contains(flattened, r => r.FullLogicalPath == $@"{AuditTreeBuilder.VirtualMissingPathPrefix}\$RORPHAN.bin");
        for (int i = 1; i < 20; i++)
        {
            Assert.Contains(flattened, r => r.FullLogicalPath == $@"{sharedDeepPrefix}\report_{i:D2}.pdf");
        }
    }

    [Fact]
    public void RingBuffer_BoundsMemoryHandlesBackpressureStreamsLargeTreesAndPersistsAcrossReopenAndConcurrency()
    {
        using var ws = new TempTestWorkspace();
        var auditDir = Path.Combine(ws.RootDir, "audit_ring");

        var opts = new AuditStoreOptions
        {
            RootDirectory = auditDir,
            RecentRingBufferCapacity = 4,
            PendingRingBufferCapacity = 3,
            LargeTreeNodeThreshold = 10,
            AutoFlushIntervalMs = 0
        };

        using (var store = new AuditLogStore(opts))
        {
            // 1. Small record enters pending ring buffer without immediate disk flush
            var r1 = MakeSyntheticDetail("small_1", nodeCount: 2, DateTimeOffset.UtcNow.AddMinutes(-10));
            store.Record(r1);
            Assert.Equal(1, store.PendingCount);
            Assert.Equal(1, store.RecentRingBufferCount);

            // 2. Large tree (>= LargeTreeNodeThreshold) streams detail straight to disk immediately
            var rLarge = MakeSyntheticDetail("large_tree", nodeCount: 15, DateTimeOffset.UtcNow.AddMinutes(-9));
            var largeSummary = store.Record(rLarge);
            Assert.True(largeSummary.CompressedBytes > 0);
            Assert.True(File.Exists(Path.Combine(auditDir, largeSummary.DetailFile!.Replace('/', Path.DirectorySeparatorChar))));

            // 3. Push more records than both PendingRingBufferCapacity (3) and RecentRingBufferCapacity (4)
            for (int i = 0; i < 8; i++)
            {
                store.Record(MakeSyntheticDetail($"batch_{i}", nodeCount: 2, DateTimeOffset.UtcNow.AddMinutes(-8 + i)));
            }

            // Recent ring buffer MUST remain bounded at capacity = 4
            Assert.Equal(4, store.RecentRingBufferCount);
            // Pending buffer stays <= capacity = 3 due to backpressure flushing
            Assert.True(store.PendingCount <= 3);

            // 4. Concurrent writes from multiple threads must lose zero records
            Parallel.For(0, 12, i =>
            {
                store.Record(MakeSyntheticDetail($"conc_{i:D2}", nodeCount: 1, DateTimeOffset.UtcNow));
            });

            Assert.Equal(4, store.RecentRingBufferCount);
            // Query triggers Flush() automatically -> all 22 records present
            var queryAll = store.Query(new AuditQueryRequest { PageSize = 100 });
            Assert.Equal(22, queryAll.TotalCount);
            Assert.Equal(0, store.PendingCount);
        }

        // Reopen fresh store from disk -> verify 100% durability after Dispose()
        using (var reopened = new AuditLogStore(opts))
        {
            Assert.Equal(4, reopened.RecentRingBufferCount);
            var all = reopened.Query(new AuditQueryRequest { PageSize = 100 });
            Assert.Equal(22, all.TotalCount);
            var largeDetail = reopened.GetDetail(all.Items.Single(i => i.SamplePaths.Contains(@"C:\Synthetic\large_tree\f0.txt")).AuditId);
            Assert.NotNull(largeDetail);
            Assert.Equal(15, largeDetail!.Summary.TotalFileCount);
        }
    }

    [Fact]
    public async Task AuditHttpEndpoints_SupportQueryTreeSearchJsonExportCsvExportAndErrorHandling()
    {
        using var ws = new TempTestWorkspace();
        var vol = ws.CreateFakeVolume("VolC");
        var auditDir = Path.Combine(ws.RootDir, "audit_http");
        var sid = "S-1-5-21-1000-1001";
        var now = DateTimeOffset.UtcNow;

        var rDir = ws.WriteRecycledDirectory(vol, sid, "API1", @"C:\Projects\DemoApp", 1024, now);
        Directory.CreateDirectory(Path.Combine(rDir, "nested"));
        File.WriteAllText(Path.Combine(rDir, "nested", "needle_target.cs"), "class Needle {}");
        File.WriteAllText(Path.Combine(rDir, "other.txt"), "hello");

        var (scanner, ops, auditStore) = CreateAuditedServices(vol, auditDir, sid);
        using (auditStore)
        {
            var snap = scanner.RefreshAll();
            var delResp = ops.PermanentDeleteItems(new DeleteRequest { ItemIds = [snap.Items[0].Id] });
            var deleteAuditId = delResp.AuditId!;

            var elevSummary = auditStore.RecordElevation(@"TESTPC\Alice", false, "inst1", true, true, 202, "ok");

            // Spin up minimal real Kestrel server on ephemeral port 0 with isolated AuditLogStore
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            builder.Services.ConfigureHttpJsonOptions(o =>
            {
                o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
                o.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
            });
            builder.Services.AddSingleton<IAuditLogStore>(auditStore);

            await using var app = builder.Build();
            app.MapGroup("/api").MapAuditEndpoints();
            await app.StartAsync();

            var address = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses.Single();

            using var client = new HttpClient { BaseAddress = new Uri(address) };

            // 1. GET /api/audit filtered by nested filename inside deleted folder!
            var searchRes = await client.GetFromJsonAsync<AuditQueryResponse>(
                "/api/audit?operationType=delete&search=needle_target.cs", ApiJsonOptions);
            Assert.NotNull(searchRes);
            Assert.Equal(1, searchRes!.TotalCount);
            Assert.Equal(deleteAuditId, searchRes.Items[0].AuditId);

            // 2. POST /api/audit/query filtered by elevate
            var postResp = await client.PostAsJsonAsync("/api/audit/query", new AuditQueryRequest
            {
                OperationTypes = [AuditOperationType.Elevate]
            }, ApiJsonOptions);
            postResp.EnsureSuccessStatusCode();
            var elevList = await postResp.Content.ReadFromJsonAsync<AuditQueryResponse>(ApiJsonOptions);
            Assert.NotNull(elevList);
            Assert.Equal(1, elevList!.TotalCount);
            Assert.Equal(elevSummary.AuditId, elevList.Items[0].AuditId);

            // 3. GET /api/audit/{id}?search=needle_target.cs returns pruned subtree
            var filteredDetail = await client.GetFromJsonAsync<AuditRecordDetailResponse>(
                $"/api/audit/{deleteAuditId}?search=needle_target.cs", ApiJsonOptions);
            Assert.NotNull(filteredDetail);
            Assert.Equal(1, filteredDetail!.MatchedNodeCount);
            var filteredRows = AuditTreeBuilder.FlattenTree(new AuditRecordDetail
            {
                Summary = filteredDetail.Summary,
                Roots = filteredDetail.Roots
            });
            Assert.Contains(filteredRows, r => r.FullLogicalPath.EndsWith(@"nested\needle_target.cs", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(filteredRows, r => r.Name == "other.txt");

            // 4. GET /api/audit/{id}/export?format=json preserves tree structure
            var jsonExportResp = await client.GetAsync($"/api/audit/{deleteAuditId}/export?format=json");
            jsonExportResp.EnsureSuccessStatusCode();
            Assert.Equal("application/json", jsonExportResp.Content.Headers.ContentType?.MediaType);
            var jsonExportBytes = await jsonExportResp.Content.ReadAsByteArrayAsync();
            using (var doc = JsonDocument.Parse(jsonExportBytes))
            {
                Assert.Equal(deleteAuditId, doc.RootElement.GetProperty("summary").GetProperty("auditId").GetString());
                Assert.Equal(JsonValueKind.Array, doc.RootElement.GetProperty("roots").ValueKind);
            }

            // 5. GET /api/audit/{id}/export?format=csv returns UTF-8 BOM flattened rows
            var csvExportResp = await client.GetAsync($"/api/audit/{deleteAuditId}/export?format=csv");
            csvExportResp.EnsureSuccessStatusCode();
            var csvBytes = await csvExportResp.Content.ReadAsByteArrayAsync();
            Assert.Equal(0xEF, csvBytes[0]);
            Assert.Equal(0xBB, csvBytes[1]);
            Assert.Equal(0xBF, csvBytes[2]);
            var csvText = Encoding.UTF8.GetString(csvBytes, 3, csvBytes.Length - 3);
            Assert.Contains(@"C:\Projects\DemoApp\nested\needle_target.cs", csvText);
            Assert.Contains(@"C:\Projects\DemoApp\other.txt", csvText);

            // Also verify elevate record CSV export has exact matching header column count
            var elevCsvResp = await client.GetAsync($"/api/audit/{elevSummary.AuditId}/export?format=csv");
            elevCsvResp.EnsureSuccessStatusCode();
            var elevCsvText = Encoding.UTF8.GetString(await elevCsvResp.Content.ReadAsByteArrayAsync()).TrimStart('\uFEFF');
            var elevLines = elevCsvText.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(2, elevLines.Length);
            Assert.Equal(elevLines[0].Split(',').Length, elevLines[1].Split(',').Length);

            // 6. Error handling: 404 for unknown/invalid ID, 400 for bad format
            var notFoundResp = await client.GetAsync("/api/audit/not_exists_123");
            Assert.Equal(HttpStatusCode.NotFound, notFoundResp.StatusCode);

            var badFormatResp = await client.GetAsync($"/api/audit/{deleteAuditId}/export?format=xml");
            Assert.Equal(HttpStatusCode.BadRequest, badFormatResp.StatusCode);

            await app.StopAsync();
        }
    }

    [Fact]
    public async Task StreamingSearchAndExport_MatchPathSubstringsFileIdsEscapedNamesAndMultiMonthHistory()
    {
        using var ws = new TempTestWorkspace();
        var auditDir = Path.Combine(ws.RootDir, "audit_stream_check");

        using (var store = new AuditLogStore(new AuditStoreOptions
        {
            RootDirectory = auditDir,
            RecentRingBufferCapacity = 2,
            AutoFlushIntervalMs = 0
        }))
        {
            var jan = new DateTimeOffset(2026, 1, 10, 8, 0, 0, TimeSpan.Zero);
            var feb = new DateTimeOffset(2026, 2, 15, 8, 0, 0, TimeSpan.Zero);
            var mar = new DateTimeOffset(2026, 3, 20, 8, 0, 0, TimeSpan.Zero);

            // Older January record pushed out of RecentRingBuffer (capacity 2)
            var janId = AuditLogStore.GenerateAuditId(jan);
            var janDetail = new AuditRecordDetail
            {
                Summary = new AuditRecordSummary
                {
                    AuditId = janId,
                    OperationType = AuditOperationType.Delete,
                    Status = AuditRecordStatus.Succeeded,
                    StartedAtUtc = jan,
                    CompletedAtUtc = jan,
                    ActorUser = @"TEST\User",
                    RequestedCount = 1,
                    SucceededCount = 1,
                    TotalNodeCount = 2,
                    TotalFileCount = 1,
                    TotalDirectoryCount = 1,
                    TotalSizeBytes = 512,
                    SamplePaths = [@"C:\Legacy\RootDir"]
                },
                Roots =
                [
                    new AuditTreeNode
                    {
                        Name = @"C:\Legacy\RootDir",
                        NodeKind = AuditNodeKind.Prefix,
                        SizeBytes = 512,
                        Children =
                        [
                            new AuditTreeNode
                            {
                                Name = "子目录",
                                NodeKind = AuditNodeKind.Directory,
                                IsOperationTarget = true,
                                SizeBytes = 512,
                                RecycleKey = "RK_JAN_99",
                                ResultStatus = "succeeded",
                                Children =
                                [
                                    new AuditTreeNode
                                    {
                                        Name = "report, \"2026\"_中文.txt",
                                        NodeKind = AuditNodeKind.File,
                                        SizeBytes = 512,
                                        NativeIdentity = new NativeFileIdentity
                                        {
                                            Kind = "file_id_128",
                                            VolumeSerialNumber = "AABBCCDD11223344",
                                            FileId = "DEAD0000BEEF1234567890ABCDEF0001"
                                        }
                                    }
                                ]
                            }
                        ]
                    }
                ]
            };

            store.Record(janDetail, flushImmediately: true);
            store.Record(MakeSyntheticDetail("feb_rec", 2, feb), flushImmediately: true);
            store.Record(MakeSyntheticDetail("mar_rec", 2, mar), flushImmediately: true);

            // 1. Streaming search across joined prefix + child path + escaped quote + Chinese chars
            var byJoinedPath = store.Query(new AuditQueryRequest { Search = @"子目录\report, ""2026""_中文.txt" });
            Assert.Equal(1, byJoinedPath.TotalCount);
            Assert.Equal(janId, byJoinedPath.Items[0].AuditId);

            // 2. Streaming search by NativeIdentity.FileId on older-month record outside ring buffer
            var byFileId = store.Query(new AuditQueryRequest { Search = "dead0000beef1234" });
            Assert.Equal(1, byFileId.TotalCount);
            Assert.Equal(janId, byFileId.Items[0].AuditId);

            // 3. Streaming search by RecycleKey
            var byKey = store.Query(new AuditQueryRequest { Search = "rk_jan_99" });
            Assert.Equal(1, byKey.TotalCount);
            Assert.Equal(janId, byKey.Items[0].AuditId);

            // 4. Streaming CSV and JSON exports match sync ExportCsv/ExportJson byte-for-byte
            var syncCsv = store.ExportCsv(janId)!;
            using var asyncCsv = new MemoryStream();
            Assert.True(await store.TryExportCsvToStreamAsync(janId, () => asyncCsv));
            Assert.Equal(syncCsv, asyncCsv.ToArray());
            var csvText = Encoding.UTF8.GetString(syncCsv, 3, syncCsv.Length - 3);
            Assert.Contains("\"C:\\Legacy\\RootDir\\子目录\\report, \"\"2026\"\"_中文.txt\"", csvText);

            var syncJson = store.ExportJson(janId)!;
            using var asyncJson = new MemoryStream();
            Assert.True(await store.TryExportJsonToStreamAsync(janId, () => asyncJson));
            Assert.Equal(syncJson, asyncJson.ToArray());
        }

        // 5. Reopen store with bounded capacity = 2 -> preloads only newest 2 while GetDetail still finds January record
        using var reopened = new AuditLogStore(new AuditStoreOptions
        {
            RootDirectory = auditDir,
            RecentRingBufferCapacity = 2,
            AutoFlushIntervalMs = 0
        });
        Assert.Equal(2, reopened.RecentRingBufferCount);
        var all = reopened.Query(new AuditQueryRequest { PageSize = 10 });
        Assert.Equal(3, all.TotalCount);
        var oldestId = all.Items[^1].AuditId;
        var oldestDetail = reopened.GetDetail(oldestId);
        Assert.NotNull(oldestDetail);
        Assert.Equal(1, oldestDetail!.Summary.TotalFileCount);
    }

    [Fact]
    public void MeasureDirectory_CountsHiddenFilesAndSkipsJunctionsWithoutTraversing()
    {
        using var ws = new TempTestWorkspace();
        var externalDir = Path.Combine(ws.RootDir, "External");
        Directory.CreateDirectory(externalDir);
        File.WriteAllBytes(Path.Combine(externalDir, "huge_external.bin"), new byte[10_000]);

        var targetDir = Path.Combine(ws.RootDir, "Measured");
        Directory.CreateDirectory(Path.Combine(targetDir, "sub"));
        var hiddenFile = Path.Combine(targetDir, "hidden.dat");
        File.WriteAllBytes(hiddenFile, new byte[256]);
        File.SetAttributes(hiddenFile, FileAttributes.Hidden | FileAttributes.System);
        File.WriteAllBytes(Path.Combine(targetDir, "sub", "normal.dat"), new byte[512]);
        TempTestWorkspace.CreateJunction(Path.Combine(targetDir, "junc"), externalDir);

        var (totalBytes, childCount, reparseSkipped) = PathSafety.MeasureDirectory(targetDir);
        Assert.Equal(256 + 512, totalBytes);
        Assert.Equal(3, childCount); // hidden.dat, sub, sub\normal.dat
        Assert.Equal(1, reparseSkipped); // junc
    }

    private static AuditRecordDetail MakeSyntheticDetail(string tag, int nodeCount, DateTimeOffset ts)
    {
        var targets = new List<CapturedAuditTarget>();
        for (int i = 0; i < nodeCount; i++)
        {
            var path = $@"C:\Synthetic\{tag}\f{i}.txt";
            targets.Add(new CapturedAuditTarget
            {
                ItemId = $"{tag}_{i}",
                OriginalPath = path,
                VolumeRoot = @"C:\",
                Sid = "S-1-5-21-1",
                Node = new AuditTreeNode
                {
                    Name = $"f{i}.txt",
                    NodeKind = AuditNodeKind.File,
                    IsOperationTarget = true,
                    SizeBytes = 64,
                    ItemId = $"{tag}_{i}",
                    RecycleKey = $"{tag}_{i}.txt",
                    ResultStatus = "succeeded"
                }
            });
        }

        var roots = AuditTreeBuilder.BuildPrefixCompressedRoots(targets);
        var stats = AuditTreeBuilder.ComputeTreeStats(roots);
        var auditId = AuditLogStore.GenerateAuditId(ts);

        return new AuditRecordDetail
        {
            Summary = new AuditRecordSummary
            {
                AuditId = auditId,
                OperationType = AuditOperationType.Delete,
                Status = AuditRecordStatus.Succeeded,
                StartedAtUtc = ts,
                CompletedAtUtc = ts,
                ActorUser = @"TESTPC\Alice",
                RequestedCount = nodeCount,
                SucceededCount = nodeCount,
                TotalNodeCount = stats.TotalNodes,
                TotalFileCount = stats.Files,
                TotalSizeBytes = stats.TotalSizeBytes,
                SamplePaths = [targets[0].OriginalPath]
            },
            Roots = roots
        };
    }

    private static int CountOccurrences(string text, string pattern)
    {
        int count = 0;
        int idx = 0;
        while ((idx = text.IndexOf(pattern, idx, StringComparison.Ordinal)) >= 0)
        {
            count++;
            idx += pattern.Length;
        }
        return count;
    }
}
