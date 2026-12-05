using System.Buffers;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using System.Text;
using RecycleBinManager.Server.Models;

namespace RecycleBinManager.Server.Services;

public sealed class RecycleBinOperations
{
    private const int MaxTextPreviewBytes = 256 * 1024; // 256 KB
    private const long MaxImagePreviewBytes = 25L * 1024 * 1024; // 25 MB
    private static readonly SearchValues<char> InvalidFileNameChars = SearchValues.Create(Path.GetInvalidFileNameChars());
    private static readonly EnumerationOptions BrowseEnumerationOptions = new()
    {
        AttributesToSkip = 0,
        IgnoreInaccessible = false,
        RecurseSubdirectories = false
    };

    // Strictly safe raster image MIME types (NEVER include image/svg+xml or text/html!)
    private static readonly Dictionary<string, string> SafeRasterImageMimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
        [".bmp"] = "image/bmp",
        [".ico"] = "image/x-icon"
    };

    private readonly RecycleBinScanner _scanner;
    private readonly IAuditLogStore? _auditStore;
    private readonly INativeFileMetadataProvider _metadataProvider;
    private readonly string? _instanceId;

    public RecycleBinOperations(
        RecycleBinScanner scanner,
        IAuditLogStore? auditStore = null,
        INativeFileMetadataProvider? metadataProvider = null,
        WorkerLifecycleCoordinator? lifecycle = null)
    {
        _scanner = scanner;
        _auditStore = auditStore;
        _metadataProvider = metadataProvider ?? new WindowsNativeFileMetadataProvider();
        _instanceId = lifecycle?.InstanceId;
    }

    private RecycleItem GetValidatedItem(ScanSnapshot snapshot, string itemId)
    {
        if (!snapshot.ItemsById.TryGetValue(itemId, out var item))
            throw new KeyNotFoundException($"未在当前扫描索引中找到条目: {itemId}");

        if (item.HasIFile && !string.IsNullOrEmpty(item.IFilePath) &&
            !PathSafety.IsInsideVolumeRecycleBin(item.IFilePath, item.VolumeRoot))
        {
            throw new RecycleBinSecurityException($"安全校验失败：$I 路径超出卷 {item.VolumeRoot} 回收站边界。");
        }

        if (item.HasRFile && !string.IsNullOrEmpty(item.RFilePath) &&
            !PathSafety.IsInsideVolumeRecycleBin(item.RFilePath, item.VolumeRoot))
        {
            throw new RecycleBinSecurityException($"安全校验失败：$R 路径超出卷 {item.VolumeRoot} 回收站边界。");
        }

        return item;
    }

    public RestorePrecheckResponse PrecheckRestore(RestorePrecheckRequest request)
    {
        var snapshot = _scanner.GetOrScanSnapshot();
        var items = new List<RestorePrecheckItem>(request.ItemIds.Count);
        var seen = new HashSet<string>(request.ItemIds.Count, StringComparer.Ordinal);
        int restorableCount = 0;
        int conflictCount = 0;
        int missingParentCount = 0;
        int unrestorableCount = 0;

        foreach (var id in request.ItemIds)
        {
            if (!seen.Add(id)) continue;

            if (!snapshot.ItemsById.TryGetValue(id, out var item))
            {
                unrestorableCount++;
                items.Add(new RestorePrecheckItem
                {
                    ItemId = id,
                    CanRestore = false,
                    Reason = "条目不存在或已被移除。"
                });
                continue;
            }

            if (item.HealthStatus != ItemHealthStatus.Normal || !item.HasRFile || string.IsNullOrWhiteSpace(item.OriginalPath))
            {
                var reason = item.HealthStatus switch
                {
                    ItemHealthStatus.OrphanI => "孤立 $I 条目缺少对应 $R 数据文件，无法还原。",
                    ItemHealthStatus.OrphanR => "孤立 $R 条目缺少 $I 原始路径元数据，请改用「提取到指定目录」。",
                    ItemHealthStatus.CorruptedI => "$I 元数据已损坏无法确定原路径，请改用「提取到指定目录」。",
                    _ => "缺少有效的 $R 数据或原始路径。"
                };

                unrestorableCount++;
                items.Add(new RestorePrecheckItem
                {
                    ItemId = item.Id,
                    OriginalName = item.OriginalName,
                    OriginalPath = item.OriginalPath,
                    VolumeRoot = item.VolumeRoot,
                    SizeBytes = item.SizeBytes,
                    CanRestore = false,
                    Reason = reason
                });
                continue;
            }

            if (!PathSafety.PathExists(item.RFilePath!))
            {
                unrestorableCount++;
                items.Add(new RestorePrecheckItem
                {
                    ItemId = item.Id,
                    OriginalName = item.OriginalName,
                    OriginalPath = item.OriginalPath,
                    VolumeRoot = item.VolumeRoot,
                    SizeBytes = item.SizeBytes,
                    CanRestore = false,
                    Reason = "磁盘上的 $R 文件已不存在，请刷新列表。"
                });
                continue;
            }

            bool targetExists = PathSafety.PathExists(item.OriginalPath);
            var parentDir = Path.GetDirectoryName(PathSafety.StripLongPathPrefix(item.OriginalPath));
            bool parentMissing = !string.IsNullOrEmpty(parentDir) && !Directory.Exists(PathSafety.ToLongPath(parentDir));

            restorableCount++;
            if (targetExists) conflictCount++;
            if (parentMissing) missingParentCount++;

            items.Add(new RestorePrecheckItem
            {
                ItemId = item.Id,
                OriginalName = item.OriginalName,
                OriginalPath = item.OriginalPath,
                VolumeRoot = item.VolumeRoot,
                SizeBytes = item.SizeBytes,
                CanRestore = true,
                TargetExists = targetExists,
                ParentDirectoryMissing = parentMissing,
                Reason = targetExists
                    ? "目标路径已存在同名文件/目录"
                    : (parentMissing ? "父目录不存在（还原时将自动创建）" : null)
            });
        }

        return new RestorePrecheckResponse
        {
            Items = items,
            RestorableCount = restorableCount,
            ConflictCount = conflictCount,
            MissingParentCount = missingParentCount,
            UnrestorableCount = unrestorableCount
        };
    }

    public BatchOperationResponse RestoreItems(RestoreRequest request)
    {
        var startedAt = DateTimeOffset.UtcNow;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var snapshot = _scanner.GetOrScanSnapshot();
        var results = new List<BatchItemResult>();
        var removedIds = new List<string>();
        var capturedTargets = _auditStore is not null ? new List<CapturedAuditTarget>() : null;

        foreach (var id in request.ItemIds.Distinct(StringComparer.Ordinal))
        {
            RecycleItem item;
            try
            {
                item = GetValidatedItem(snapshot, id);
            }
            catch (Exception ex)
            {
                results.Add(new BatchItemResult
                {
                    ItemId = id,
                    Status = "failed",
                    Message = ex.Message
                });
                capturedTargets?.Add(AuditTreeBuilder.CreateMissingItemTarget(id, ex.Message));
                continue;
            }

            // Capture complete metadata & directory tree BEFORE any disk mutation occurs
            var captured = capturedTargets is not null
                ? AuditTreeBuilder.CaptureItemPreOperation(item, _metadataProvider)
                : null;

            if (item.HealthStatus != ItemHealthStatus.Normal || !item.HasRFile ||
                string.IsNullOrWhiteSpace(item.RFilePath) || string.IsNullOrWhiteSpace(item.OriginalPath))
            {
                var failRes = new BatchItemResult
                {
                    ItemId = item.Id,
                    OriginalName = item.OriginalName,
                    Status = "failed",
                    Message = "仅正常配对的条目支持原位还原，异常项请使用提取或清理。"
                };
                results.Add(failRes);
                if (captured is not null)
                    capturedTargets!.Add(AuditTreeBuilder.AttachResult(captured, failRes));
                continue;
            }

            try
            {
                var targetPath = item.OriginalPath;
                bool isDir = item.EntryType == EntryType.Directory;

                if (PathSafety.PathExists(targetPath))
                {
                    switch (request.ConflictStrategy)
                    {
                        case ConflictStrategy.Skip:
                            var skipRes = new BatchItemResult
                            {
                                ItemId = item.Id,
                                OriginalName = item.OriginalName,
                                Status = "skipped",
                                OutputPath = targetPath,
                                Message = "目标已存在，按策略跳过。"
                            };
                            results.Add(skipRes);
                            if (captured is not null)
                                capturedTargets!.Add(AuditTreeBuilder.AttachResult(captured, skipRes));
                            continue;

                        case ConflictStrategy.Rename:
                            targetPath = PathSafety.GenerateUniqueRenamePath(targetPath, isDir);
                            break;

                        case ConflictStrategy.Overwrite:
                            PathSafety.SafeDelete(targetPath);
                            break;
                    }
                }

                PathSafety.SafeMove(item.RFilePath, targetPath);

                if (item.HasIFile && !string.IsNullOrEmpty(item.IFilePath) &&
                    PathSafety.IsInsideVolumeRecycleBin(item.IFilePath, item.VolumeRoot))
                {
                    PathSafety.SafeDelete(item.IFilePath);
                }

                removedIds.Add(item.Id);
                var okRes = new BatchItemResult
                {
                    ItemId = item.Id,
                    OriginalName = item.OriginalName,
                    Status = "succeeded",
                    OutputPath = targetPath,
                    Message = targetPath == item.OriginalPath ? "已还原到原路径。" : $"已重命名还原到: {targetPath}"
                };
                results.Add(okRes);
                if (captured is not null)
                    capturedTargets!.Add(AuditTreeBuilder.AttachResult(captured, okRes));
            }
            catch (Exception ex)
            {
                var errRes = new BatchItemResult
                {
                    ItemId = item.Id,
                    OriginalName = item.OriginalName,
                    Status = "failed",
                    Message = $"还原失败: {ex.Message}",
                    RequiresElevation = PermissionClassifier.RequiresElevation(ex, snapshot.IsAdministrator)
                };
                results.Add(errRes);
                if (captured is not null)
                    capturedTargets!.Add(AuditTreeBuilder.AttachResult(captured, errRes));
            }
        }

        _scanner.RemoveItemsFromCache(removedIds);
        sw.Stop();

        var auditId = TryRecordBatchAudit(
            AuditOperationType.Restore,
            snapshot,
            startedAt,
            sw.ElapsedMilliseconds,
            new AuditRequestParameters { ConflictStrategy = request.ConflictStrategy },
            results,
            capturedTargets);

        return BuildBatchResponse(results, auditId);
    }

    public BatchOperationResponse ExtractItems(ExtractRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.TargetDirectory) || !Path.IsPathRooted(request.TargetDirectory))
            throw new ArgumentException("请提供有效的绝对目标目录路径。");

        var targetRoot = Path.GetFullPath(PathSafety.StripLongPathPrefix(request.TargetDirectory));
        if (targetRoot.Contains("$Recycle.Bin", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("目标目录不能位于 $Recycle.Bin 内部。");

        var startedAt = DateTimeOffset.UtcNow;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var snapshot = _scanner.GetOrScanSnapshot();
        Directory.CreateDirectory(PathSafety.ToLongPath(targetRoot));
        var results = new List<BatchItemResult>();
        var removedIds = new List<string>();
        var capturedTargets = _auditStore is not null ? new List<CapturedAuditTarget>() : null;

        foreach (var id in request.ItemIds.Distinct(StringComparer.Ordinal))
        {
            RecycleItem item;
            try
            {
                item = GetValidatedItem(snapshot, id);
            }
            catch (Exception ex)
            {
                results.Add(new BatchItemResult
                {
                    ItemId = id,
                    Status = "failed",
                    Message = ex.Message,
                    RequiresElevation = PermissionClassifier.RequiresElevation(ex, snapshot.IsAdministrator)
                });
                capturedTargets?.Add(AuditTreeBuilder.CreateMissingItemTarget(id, ex.Message));
                continue;
            }

            // Capture complete metadata & directory tree BEFORE extracting (and before optional DeleteAfterExtract)
            var captured = capturedTargets is not null
                ? AuditTreeBuilder.CaptureItemPreOperation(item, _metadataProvider)
                : null;

            if (!item.HasRFile || string.IsNullOrWhiteSpace(item.RFilePath) || !PathSafety.PathExists(item.RFilePath))
            {
                var failRes = new BatchItemResult
                {
                    ItemId = item.Id,
                    OriginalName = item.OriginalName,
                    Status = "failed",
                    Message = "该条目缺少 $R 数据文件，无法提取。"
                };
                results.Add(failRes);
                if (captured is not null)
                    capturedTargets!.Add(AuditTreeBuilder.AttachResult(captured, failRes));
                continue;
            }

            try
            {
                var destinationPath = BuildExtractDestinationPath(targetRoot, item, request.Mode);
                if (!PathSafety.IsStrictlyUnderDirectory(destinationPath, targetRoot))
                {
                    throw new RecycleBinSecurityException("计算出的提取目标路径超出指定目录范围。");
                }

                bool isDir = item.EntryType == EntryType.Directory;
                bool overwrite = false;

                if (PathSafety.PathExists(destinationPath))
                {
                    switch (request.ConflictStrategy)
                    {
                        case ConflictStrategy.Skip:
                            var skipRes = new BatchItemResult
                            {
                                ItemId = item.Id,
                                OriginalName = item.OriginalName,
                                Status = "skipped",
                                OutputPath = destinationPath,
                                Message = "目标已存在，按策略跳过。"
                            };
                            results.Add(skipRes);
                            if (captured is not null)
                                capturedTargets!.Add(AuditTreeBuilder.AttachResult(captured, skipRes));
                            continue;

                        case ConflictStrategy.Rename:
                            destinationPath = PathSafety.GenerateUniqueRenamePath(destinationPath, isDir);
                            break;

                        case ConflictStrategy.Overwrite:
                            overwrite = true;
                            break;
                    }
                }

                PathSafety.SafeCopy(item.RFilePath, destinationPath, overwrite);

                if (request.DeleteAfterExtract)
                {
                    PathSafety.SafeDelete(item.RFilePath);
                    if (item.HasIFile && !string.IsNullOrEmpty(item.IFilePath) &&
                        PathSafety.IsInsideVolumeRecycleBin(item.IFilePath, item.VolumeRoot))
                    {
                        PathSafety.SafeDelete(item.IFilePath);
                    }
                    removedIds.Add(item.Id);
                }

                var okRes = new BatchItemResult
                {
                    ItemId = item.Id,
                    OriginalName = item.OriginalName,
                    Status = "succeeded",
                    OutputPath = destinationPath,
                    Message = request.DeleteAfterExtract ? "已提取并从回收站移除。" : "已成功提取。"
                };
                results.Add(okRes);
                if (captured is not null)
                    capturedTargets!.Add(AuditTreeBuilder.AttachResult(captured, okRes));
            }
            catch (Exception ex)
            {
                var errRes = new BatchItemResult
                {
                    ItemId = item.Id,
                    OriginalName = item.OriginalName,
                    Status = "failed",
                    Message = $"提取失败: {ex.Message}",
                    RequiresElevation = PermissionClassifier.RequiresElevation(ex, snapshot.IsAdministrator)
                };
                results.Add(errRes);
                if (captured is not null)
                    capturedTargets!.Add(AuditTreeBuilder.AttachResult(captured, errRes));
            }
        }

        if (removedIds.Count > 0)
            _scanner.RemoveItemsFromCache(removedIds);

        sw.Stop();

        var auditId = TryRecordBatchAudit(
            AuditOperationType.Extract,
            snapshot,
            startedAt,
            sw.ElapsedMilliseconds,
            new AuditRequestParameters
            {
                TargetDirectory = targetRoot,
                ExtractMode = request.Mode,
                ConflictStrategy = request.ConflictStrategy,
                DeleteAfterExtract = request.DeleteAfterExtract
            },
            results,
            capturedTargets);

        return BuildBatchResponse(results, auditId);
    }

    public DeleteSummaryResponse GetDeleteSummary(DeleteSummaryRequest request)
    {
        var snapshot = _scanner.GetOrScanSnapshot();
        var seen = new HashSet<string>(request.ItemIds.Count, StringComparer.Ordinal);
        var volMap = new Dictionary<string, (string Key, string FileSystem, int Count, long Size)>(StringComparer.OrdinalIgnoreCase);

        int totalCount = 0;
        long totalSizeBytes = 0;
        int directoryCount = 0;
        int orphanCount = 0;

        foreach (var id in request.ItemIds)
        {
            if (!seen.Add(id) || !snapshot.ItemsById.TryGetValue(id, out var item))
                continue;

            totalCount++;
            totalSizeBytes += item.SizeBytes;
            if (item.EntryType == EntryType.Directory) directoryCount++;
            if (item.HealthStatus != ItemHealthStatus.Normal) orphanCount++;

            ref var acc = ref CollectionsMarshal.GetValueRefOrAddDefault(volMap, item.VolumeRoot, out bool exists);
            if (!exists)
            {
                acc.Key = item.VolumeRoot;
                acc.FileSystem = item.FileSystem;
            }
            acc.Count++;
            acc.Size += item.SizeBytes;
        }

        var byVolume = new List<StatBucket>(volMap.Count);
        foreach (var v in volMap.Values)
        {
            byVolume.Add(new StatBucket
            {
                Key = v.Key,
                Label = v.Key.TrimEnd('\\'),
                SubLabel = v.FileSystem,
                Count = v.Count,
                SizeBytes = v.Size
            });
        }
        byVolume.Sort(static (a, b) => b.SizeBytes.CompareTo(a.SizeBytes));

        return new DeleteSummaryResponse
        {
            TotalCount = totalCount,
            TotalSizeBytes = totalSizeBytes,
            DirectoryCount = directoryCount,
            OrphanCount = orphanCount,
            ByVolume = byVolume
        };
    }

    public BatchOperationResponse PermanentDeleteItems(DeleteRequest request)
    {
        var startedAt = DateTimeOffset.UtcNow;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var snapshot = _scanner.GetOrScanSnapshot();
        var results = new List<BatchItemResult>();
        var removedIds = new List<string>();
        var capturedTargets = _auditStore is not null ? new List<CapturedAuditTarget>() : null;

        foreach (var id in request.ItemIds.Distinct(StringComparer.Ordinal))
        {
            RecycleItem item;
            try
            {
                item = GetValidatedItem(snapshot, id);
            }
            catch (Exception ex)
            {
                results.Add(new BatchItemResult
                {
                    ItemId = id,
                    Status = "failed",
                    Message = ex.Message
                });
                capturedTargets?.Add(AuditTreeBuilder.CreateMissingItemTarget(id, ex.Message));
                continue;
            }

            // Capture complete metadata & directory tree BEFORE permanently deleting disk files
            var captured = capturedTargets is not null
                ? AuditTreeBuilder.CaptureItemPreOperation(item, _metadataProvider)
                : null;

            try
            {
                if (item.HasRFile && !string.IsNullOrEmpty(item.RFilePath))
                {
                    if (!PathSafety.IsInsideVolumeRecycleBin(item.RFilePath, item.VolumeRoot))
                        throw new RecycleBinSecurityException("$R 路径超出回收站安全边界。");
                    PathSafety.SafeDelete(item.RFilePath);
                }

                if (item.HasIFile && !string.IsNullOrEmpty(item.IFilePath))
                {
                    if (!PathSafety.IsInsideVolumeRecycleBin(item.IFilePath, item.VolumeRoot))
                        throw new RecycleBinSecurityException("$I 路径超出回收站安全边界。");
                    PathSafety.SafeDelete(item.IFilePath);
                }

                removedIds.Add(item.Id);
                var okRes = new BatchItemResult
                {
                    ItemId = item.Id,
                    OriginalName = item.OriginalName,
                    Status = "succeeded",
                    Message = "已永久删除。"
                };
                results.Add(okRes);
                if (captured is not null)
                    capturedTargets!.Add(AuditTreeBuilder.AttachResult(captured, okRes));
            }
            catch (Exception ex)
            {
                var errRes = new BatchItemResult
                {
                    ItemId = item.Id,
                    OriginalName = item.OriginalName,
                    Status = "failed",
                    Message = $"永久删除失败: {ex.Message}",
                    RequiresElevation = PermissionClassifier.RequiresElevation(ex, snapshot.IsAdministrator)
                };
                results.Add(errRes);
                if (captured is not null)
                    capturedTargets!.Add(AuditTreeBuilder.AttachResult(captured, errRes));
            }
        }

        _scanner.RemoveItemsFromCache(removedIds);
        sw.Stop();

        var auditId = TryRecordBatchAudit(
            AuditOperationType.Delete,
            snapshot,
            startedAt,
            sw.ElapsedMilliseconds,
            null,
            results,
            capturedTargets);

        return BuildBatchResponse(results, auditId);
    }

    public DiskUsageMeasureResponse MeasureItemDiskUsage(string itemId)
    {
        var snapshot = _scanner.GetOrScanSnapshot();
        var item = GetValidatedItem(snapshot, itemId);

        if (!item.HasRFile || string.IsNullOrWhiteSpace(item.RFilePath) || !PathSafety.PathExists(item.RFilePath))
        {
            return new DiskUsageMeasureResponse
            {
                ItemId = item.Id,
                ActualDiskSizeBytes = 0,
                ChildItemCount = 0,
                ReparsePointSkippedCount = 0
            };
        }

        var (bytes, children, skipped) = PathSafety.MeasureDirectory(item.RFilePath);
        _scanner.UpdateMeasuredDiskUsage(item.Id, bytes, children);

        return new DiskUsageMeasureResponse
        {
            ItemId = item.Id,
            ActualDiskSizeBytes = bytes,
            ChildItemCount = children,
            ReparsePointSkippedCount = skipped
        };
    }

    public DirectoryBrowseResponse BrowseDirectory(string itemId, string? relativePath, int page = 1, int pageSize = 200)
    {
        var snapshot = _scanner.GetOrScanSnapshot();
        var item = GetValidatedItem(snapshot, itemId);

        if (!item.HasRFile || string.IsNullOrWhiteSpace(item.RFilePath) || item.EntryType != EntryType.Directory)
            throw new InvalidOperationException("该条目不是可浏览的被删目录。");

        var resolvedDir = PathSafety.ResolveSafeSubPath(item.RFilePath, relativePath, allowRoot: true);
        var longResolved = PathSafety.ToLongPath(resolvedDir);

        if (!PathSafety.TryGetAttributes(longResolved, out var dirAttr) || !dirAttr.HasFlag(FileAttributes.Directory))
            throw new DirectoryNotFoundException("目标子目录不存在。");

        if (dirAttr.HasFlag(FileAttributes.ReparsePoint))
            throw new RecycleBinSecurityException("禁止展开重解析点/符号链接目录。");

        var cleanRoot = Path.GetFullPath(PathSafety.StripLongPathPrefix(item.RFilePath))
            .TrimEnd(Path.DirectorySeparatorChar);
        var currentRel = string.IsNullOrWhiteSpace(relativePath)
            ? ""
            : Path.GetRelativePath(cleanRoot, resolvedDir).Replace('\\', '/');
        if (currentRel == ".") currentRel = "";
        var relPrefix = string.IsNullOrEmpty(currentRel) ? "" : currentRel + "/";

        var entries = new List<DirectoryEntryItem>();
        var enumerable = new FileSystemEnumerable<DirectoryEntryItem>(
            longResolved,
            (ref FileSystemEntry entry) =>
            {
                var name = new string(entry.FileName);
                var attr = entry.Attributes;
                bool isDir = attr.HasFlag(FileAttributes.Directory);
                bool isReparse = attr.HasFlag(FileAttributes.ReparsePoint);
                return new DirectoryEntryItem
                {
                    Name = name,
                    RelativePath = string.IsNullOrEmpty(relPrefix) ? name : relPrefix + name,
                    IsDirectory = isDir,
                    IsReparsePoint = isReparse,
                    SizeBytes = isDir ? 0 : entry.Length,
                    LastWriteUtc = entry.LastWriteTimeUtc,
                    Extension = isDir ? "" : Path.GetExtension(name).ToLowerInvariant()
                };
            },
            BrowseEnumerationOptions);

        foreach (var entry in enumerable)
        {
            entries.Add(entry);
        }

        entries.Sort(static (a, b) =>
        {
            int cmp = b.IsDirectory.CompareTo(a.IsDirectory);
            return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
        });

        pageSize = Math.Clamp(pageSize, 1, 1000);
        page = Math.Max(1, page);
        int offset = (page - 1) * pageSize;
        int take = Math.Min(pageSize, Math.Max(0, entries.Count - offset));
        var paged = take > 0 ? entries.GetRange(offset, take) : [];

        return new DirectoryBrowseResponse
        {
            ItemId = item.Id,
            CurrentRelativePath = currentRel,
            Entries = paged,
            TotalEntries = entries.Count,
            Page = page,
            PageSize = pageSize,
            HasMore = page * pageSize < entries.Count
        };
    }

    public FilePreviewResponse PreviewFile(string itemId, string? relativePath)
    {
        var snapshot = _scanner.GetOrScanSnapshot();
        var item = GetValidatedItem(snapshot, itemId);

        if (!item.HasRFile || string.IsNullOrWhiteSpace(item.RFilePath))
        {
            return new FilePreviewResponse
            {
                ItemId = item.Id,
                Kind = "error",
                Message = "该条目缺少 $R 数据，无法预览。"
            };
        }

        string targetFile;
        string displayName;
        string cleanRel = "";

        if (item.EntryType == EntryType.Directory)
        {
            if (string.IsNullOrWhiteSpace(relativePath))
            {
                return new FilePreviewResponse
                {
                    ItemId = item.Id,
                    Kind = "unsupported",
                    Message = "请选择目录中的具体文件进行预览。"
                };
            }

            targetFile = PathSafety.ResolveSafeSubPath(item.RFilePath, relativePath, allowRoot: false);
            displayName = Path.GetFileName(targetFile);
            var cleanRoot = Path.GetFullPath(PathSafety.StripLongPathPrefix(item.RFilePath));
            cleanRel = Path.GetRelativePath(cleanRoot, targetFile).Replace('\\', '/');
        }
        else
        {
            targetFile = item.RFilePath;
            displayName = !string.IsNullOrEmpty(item.OriginalName) ? item.OriginalName : Path.GetFileName(targetFile);
        }

        var longFile = PathSafety.ToLongPath(targetFile);
        if (!PathSafety.TryGetAttributes(longFile, out var attr))
        {
            return new FilePreviewResponse
            {
                ItemId = item.Id,
                RelativePath = cleanRel,
                FileName = displayName,
                Kind = "error",
                Message = "目标文件不存在。"
            };
        }

        if (attr.HasFlag(FileAttributes.Directory) || attr.HasFlag(FileAttributes.ReparsePoint))
        {
            return new FilePreviewResponse
            {
                ItemId = item.Id,
                RelativePath = cleanRel,
                FileName = displayName,
                Kind = "unsupported",
                Message = attr.HasFlag(FileAttributes.ReparsePoint) ? "不支持预览符号链接或重解析点。" : "不支持直接预览目录。"
            };
        }

        var fi = new FileInfo(longFile);
        var ext = Path.GetExtension(displayName).ToLowerInvariant();

        // Safe raster image preview (SVG is deliberately excluded and handled as plain text)
        if (SafeRasterImageMimeTypes.TryGetValue(ext, out var mimeType))
        {
            if (fi.Length > MaxImagePreviewBytes)
            {
                return new FilePreviewResponse
                {
                    ItemId = item.Id,
                    RelativePath = cleanRel,
                    FileName = displayName,
                    Kind = "unsupported",
                    FileSizeBytes = fi.Length,
                    Message = "图片体积超过 25 MB 预览上限。"
                };
            }

            var encodedRel = string.IsNullOrEmpty(cleanRel) ? "" : $"?path={Uri.EscapeDataString(cleanRel)}";
            return new FilePreviewResponse
            {
                ItemId = item.Id,
                RelativePath = cleanRel,
                FileName = displayName,
                Kind = "image",
                MimeType = mimeType,
                ImageUrl = $"/api/items/{Uri.EscapeDataString(item.Id)}/raw-image{encodedRel}",
                FileSizeBytes = fi.Length
            };
        }

        // Read bounded prefix for text/binary detection using a pooled buffer (avoids 256 KB LOH allocation)
        int toRead = (int)Math.Min(fi.Length, MaxTextPreviewBytes);
        byte[]? rented = toRead > 0 ? ArrayPool<byte>.Shared.Rent(toRead) : null;
        try
        {
            int offset = 0;
            if (toRead > 0)
            {
                using var fs = new FileStream(longFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                while (offset < toRead)
                {
                    int read = fs.Read(rented!, offset, toRead - offset);
                    if (read == 0) break;
                    offset += read;
                }
            }

            var data = offset > 0 ? rented.AsSpan(0, offset) : ReadOnlySpan<byte>.Empty;

            if (LooksBinary(data))
            {
                return new FilePreviewResponse
                {
                    ItemId = item.Id,
                    RelativePath = cleanRel,
                    FileName = displayName,
                    Kind = "binary",
                    FileSizeBytes = fi.Length,
                    Message = "检测到二进制文件内容，不支持文本预览。"
                };
            }

            var text = DecodeText(data);
            return new FilePreviewResponse
            {
                ItemId = item.Id,
                RelativePath = cleanRel,
                FileName = displayName,
                Kind = "text",
                MimeType = "text/plain; charset=utf-8",
                Content = text,
                FileSizeBytes = fi.Length,
                Truncated = fi.Length > MaxTextPreviewBytes
            };
        }
        catch (Exception ex)
        {
            return new FilePreviewResponse
            {
                ItemId = item.Id,
                RelativePath = cleanRel,
                FileName = displayName,
                Kind = "error",
                FileSizeBytes = fi.Length,
                Message = $"无法读取文件进行预览: {ex.Message}",
                RequiresElevation = PermissionClassifier.RequiresElevation(ex, snapshot.IsAdministrator)
            };
        }
        finally
        {
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public (string LongFilePath, string MimeType) ResolveSafeImageStream(string itemId, string? relativePath)
    {
        var snapshot = _scanner.GetOrScanSnapshot();
        var item = GetValidatedItem(snapshot, itemId);

        if (!item.HasRFile || string.IsNullOrWhiteSpace(item.RFilePath))
            throw new FileNotFoundException("缺少 $R 文件。");

        string targetFile;
        string displayName;

        if (item.EntryType == EntryType.Directory)
        {
            targetFile = PathSafety.ResolveSafeSubPath(item.RFilePath, relativePath, allowRoot: false);
            displayName = Path.GetFileName(targetFile);
        }
        else
        {
            targetFile = item.RFilePath;
            displayName = !string.IsNullOrEmpty(item.OriginalName) ? item.OriginalName : Path.GetFileName(targetFile);
        }

        var ext = Path.GetExtension(displayName).ToLowerInvariant();
        if (!SafeRasterImageMimeTypes.TryGetValue(ext, out var mimeType))
            throw new RecycleBinSecurityException("仅允许安全光栅图片格式直接输出。");

        var longPath = PathSafety.ToLongPath(targetFile);
        if (!PathSafety.TryGetAttributes(longPath, out var attr) ||
            attr.HasFlag(FileAttributes.Directory) ||
            attr.HasFlag(FileAttributes.ReparsePoint))
        {
            throw new FileNotFoundException("图片文件不可用。");
        }

        if (new FileInfo(longPath).Length > MaxImagePreviewBytes)
            throw new InvalidOperationException("图片超过预览大小限制。");

        return (longPath, mimeType);
    }

    private static string BuildExtractDestinationPath(string targetRoot, RecycleItem item, ExtractMode mode)
    {
        if (mode == ExtractMode.Flat)
        {
            var safeName = SanitizeFileName(
                !string.IsNullOrWhiteSpace(item.OriginalName) ? item.OriginalName : $"$R{item.RecycleKey}");
            return Path.Combine(targetRoot, safeName);
        }

        // PreserveStructure
        if (!string.IsNullOrWhiteSpace(item.OriginalPath))
        {
            var cleaned = PathSafety.StripLongPathPrefix(item.OriginalPath).Trim();
            var segments = new List<string>();

            if (cleaned.Length >= 2 && cleaned[1] == ':')
            {
                segments.Add(char.ToUpperInvariant(cleaned[0]).ToString());
                var rest = cleaned[2..].TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                segments.AddRange(rest.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries));
            }
            else
            {
                segments.AddRange(cleaned.TrimStart('\\', '/').Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries));
            }

            var safeSegments = segments
                .Where(s => s != "." && s != "..")
                .Select(SanitizeFileName)
                .Where(s => !string.IsNullOrEmpty(s))
                .ToArray();

            if (safeSegments.Length > 0)
            {
                return Path.Combine([targetRoot, .. safeSegments]);
            }
        }

        var volLabel = SanitizeFileName(item.VolumeRoot.Replace(":", "").TrimEnd('\\'));
        var sidSafe = SanitizeFileName(item.Sid);
        var keySafe = SanitizeFileName($"$R{item.RecycleKey}");
        return Path.Combine(targetRoot, "_orphan_r", volLabel, sidSafe, keySafe);
    }

    private static string SanitizeFileName(string name)
    {
        var span = name.AsSpan();
        if (span.IndexOfAny(InvalidFileNameChars) < 0)
        {
            var trimmed = name.Trim();
            return trimmed is "" or "." or ".." ? "_" : trimmed;
        }

        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            sb.Append(InvalidFileNameChars.Contains(ch) ? '_' : ch);
        }
        var res = sb.ToString().Trim();
        return res is "" or "." or ".." ? "_" : res;
    }

    private static bool LooksBinary(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length == 0) return false;

        // Allow UTF-16 BOM text files
        if (buffer.Length >= 2 &&
            ((buffer[0] == 0xFF && buffer[1] == 0xFE) || (buffer[0] == 0xFE && buffer[1] == 0xFF)))
        {
            return false;
        }

        int checkLen = Math.Min(buffer.Length, 8192);
        int controlCount = 0;
        for (int i = 0; i < checkLen; i++)
        {
            byte b = buffer[i];
            if (b == 0) return true;
            if (b < 0x09 || (b > 0x0D && b < 0x20))
                controlCount++;
        }

        return controlCount > checkLen * 0.15;
    }

    private static string DecodeText(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length == 0) return string.Empty;
        if (buffer.Length >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF)
            return Encoding.UTF8.GetString(buffer[3..]);
        if (buffer.Length >= 2 && buffer[0] == 0xFF && buffer[1] == 0xFE)
            return Encoding.Unicode.GetString(buffer[2..]);
        if (buffer.Length >= 2 && buffer[0] == 0xFE && buffer[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(buffer[2..]);

        return Encoding.UTF8.GetString(buffer);
    }

    private string? TryRecordBatchAudit(
        AuditOperationType operationType,
        ScanSnapshot snapshot,
        DateTimeOffset startedAtUtc,
        long durationMs,
        AuditRequestParameters? requestParameters,
        List<BatchItemResult> results,
        List<CapturedAuditTarget>? capturedTargets)
    {
        if (_auditStore is null || capturedTargets is null || results.Count == 0)
            return null;

        try
        {
            var completedAtUtc = DateTimeOffset.UtcNow;
            var roots = AuditTreeBuilder.BuildPrefixCompressedRoots(capturedTargets);
            var (totalNodes, totalFiles, totalDirs, totalReparse, totalSize) = AuditTreeBuilder.ComputeTreeStats(roots);

            int succeeded = 0, skipped = 0, failed = 0;
            bool requiresElevation = false;
            for (int i = 0; i < results.Count; i++)
            {
                var r = results[i];
                if (r.Status == "succeeded") succeeded++;
                else if (r.Status == "skipped") skipped++;
                else if (r.Status == "failed") failed++;
                if (r.RequiresElevation) requiresElevation = true;
            }

            var status = ComputeBatchStatus(results.Count, succeeded, skipped, failed);

            var volSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var sidSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var sampleSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var samplePaths = new List<string>(5);

            for (int i = 0; i < capturedTargets.Count; i++)
            {
                var t = capturedTargets[i];
                if (!string.IsNullOrWhiteSpace(t.VolumeRoot)) volSet.Add(t.VolumeRoot);
                if (!string.IsNullOrWhiteSpace(t.Sid)) sidSet.Add(t.Sid);
                if (samplePaths.Count < 5)
                {
                    var sample = !string.IsNullOrWhiteSpace(t.OriginalPath) ? t.OriginalPath : t.Node.Name;
                    if (!string.IsNullOrWhiteSpace(sample) && sampleSet.Add(sample))
                        samplePaths.Add(sample);
                }
            }

            var volumes = volSet.ToList();
            volumes.Sort(StringComparer.OrdinalIgnoreCase);
            var sids = sidSet.ToList();
            sids.Sort(StringComparer.OrdinalIgnoreCase);

            var auditId = AuditLogStore.GenerateAuditId(startedAtUtc);
            var summary = new AuditRecordSummary
            {
                AuditId = auditId,
                SchemaVersion = AuditPolicies.CurrentSchemaVersion,
                MetadataPolicy = AuditPolicies.MetadataOnlyNoContentRead,
                OperationType = operationType,
                Status = status,
                StartedAtUtc = startedAtUtc,
                CompletedAtUtc = completedAtUtc,
                DurationMs = durationMs,
                ActorUser = snapshot.CurrentUser,
                IsAdministrator = snapshot.IsAdministrator,
                MachineName = Environment.MachineName,
                InstanceId = _instanceId,
                RequestParameters = requestParameters,
                RequestedCount = results.Count,
                SucceededCount = succeeded,
                SkippedCount = skipped,
                FailedCount = failed,
                RequiresElevation = requiresElevation,
                TotalNodeCount = totalNodes,
                TotalFileCount = totalFiles,
                TotalDirectoryCount = totalDirs,
                TotalReparsePointCount = totalReparse,
                TotalSizeBytes = totalSize,
                Volumes = volumes,
                Sids = sids,
                SamplePaths = samplePaths
            };

            var recorded = _auditStore.Record(new AuditRecordDetail
            {
                Summary = summary,
                Roots = roots
            });

            return recorded.AuditId;
        }
        catch
        {
            // Never let audit recording errors break already-executed file operations
            return null;
        }
    }

    private static AuditRecordStatus ComputeBatchStatus(int total, int succeeded, int skipped, int failed)
    {
        if (total == 0) return AuditRecordStatus.Skipped;
        if (failed == 0 && skipped == 0) return AuditRecordStatus.Succeeded;
        if (succeeded == 0 && failed == 0 && skipped > 0) return AuditRecordStatus.Skipped;
        if (succeeded == 0 && skipped == 0 && failed > 0) return AuditRecordStatus.Failed;
        return AuditRecordStatus.Partial;
    }

    private static BatchOperationResponse BuildBatchResponse(List<BatchItemResult> results, string? auditId = null)
    {
        int succeeded = 0, skipped = 0, failed = 0;
        bool requiresElevation = false;
        for (int i = 0; i < results.Count; i++)
        {
            var r = results[i];
            if (r.Status == "succeeded") succeeded++;
            else if (r.Status == "skipped") skipped++;
            else if (r.Status == "failed") failed++;
            if (r.RequiresElevation) requiresElevation = true;
        }

        return new BatchOperationResponse
        {
            AuditId = auditId,
            TotalRequested = results.Count,
            SucceededCount = succeeded,
            SkippedCount = skipped,
            FailedCount = failed,
            RequiresElevation = requiresElevation,
            Results = results
        };
    }
}
