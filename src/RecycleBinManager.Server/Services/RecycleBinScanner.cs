using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using RecycleBinManager.Server.Models;

namespace RecycleBinManager.Server.Services;

public sealed class RecycleBinScanner
{
    private readonly IVolumeEnumerator _volumeEnumerator;
    private readonly ISidResolver _sidResolver;
    private readonly object _lock = new();
    private ScanSnapshot? _snapshot;

    public RecycleBinScanner(IVolumeEnumerator volumeEnumerator, ISidResolver sidResolver)
    {
        _volumeEnumerator = volumeEnumerator;
        _sidResolver = sidResolver;
    }

    public ScanSnapshot GetOrScanSnapshot()
    {
        lock (_lock)
        {
            if (_snapshot is not null)
                return _snapshot;
        }

        return RefreshAll();
    }

    public ScanSnapshot RefreshAll()
    {
        var sw = Stopwatch.StartNew();
        var descriptors = _volumeEnumerator.EnumerateVolumes();
        var now = DateTimeOffset.UtcNow;

        var volumeResults = new ConcurrentBag<(VolumeInfo Volume, List<UserBinInfo> UserBins, List<RecycleItem> Items)>();

        Parallel.ForEach(descriptors, desc =>
        {
            var res = ScanSingleVolume(desc, now);
            volumeResults.Add(res);
        });

        var orderedVolumes = volumeResults
            .OrderBy(r => r.Volume.RootPath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var volumes = orderedVolumes.Select(r => r.Volume).ToList();
        var userBins = orderedVolumes.SelectMany(r => r.UserBins)
            .OrderBy(u => u.VolumeRoot, StringComparer.OrdinalIgnoreCase)
            .ThenBy(u => u.Sid, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var items = orderedVolumes.SelectMany(r => r.Items).ToList();
        var byId = items.ToDictionary(i => i.Id, StringComparer.Ordinal);

        sw.Stop();
        var snapshot = new ScanSnapshot
        {
            ScannedAtUtc = now,
            ScanDurationMs = sw.ElapsedMilliseconds,
            IsAdministrator = _sidResolver.IsCurrentProcessAdministrator(),
            CurrentUser = _sidResolver.GetCurrentUserName(),
            Volumes = volumes,
            UserBins = userBins,
            Items = items,
            ItemsById = byId
        };

        lock (_lock)
        {
            _snapshot = snapshot;
        }

        return snapshot;
    }

    public ScanSnapshot RefreshVolume(string volumeRoot)
    {
        var normalizedTarget = PathSafety.NormalizeRootPath(volumeRoot);
        var current = GetOrScanSnapshot();
        var descriptors = _volumeEnumerator.EnumerateVolumes();
        var targetDesc = descriptors.FirstOrDefault(d =>
            string.Equals(PathSafety.NormalizeRootPath(d.RootPath), normalizedTarget, StringComparison.OrdinalIgnoreCase));

        if (targetDesc is null)
        {
            return RefreshAll();
        }

        var sw = Stopwatch.StartNew();
        var now = DateTimeOffset.UtcNow;
        var rescanned = ScanSingleVolume(targetDesc, now);
        sw.Stop();

        lock (_lock)
        {
            var baseSnapshot = _snapshot ?? current;
            var volumes = baseSnapshot.Volumes
                .Where(v => !string.Equals(v.RootPath, normalizedTarget, StringComparison.OrdinalIgnoreCase))
                .Append(rescanned.Volume)
                .OrderBy(v => v.RootPath, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var userBins = baseSnapshot.UserBins
                .Where(u => !string.Equals(u.VolumeRoot, normalizedTarget, StringComparison.OrdinalIgnoreCase))
                .Concat(rescanned.UserBins)
                .OrderBy(u => u.VolumeRoot, StringComparer.OrdinalIgnoreCase)
                .ThenBy(u => u.Sid, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var items = baseSnapshot.Items
                .Where(i => !string.Equals(i.VolumeRoot, normalizedTarget, StringComparison.OrdinalIgnoreCase))
                .Concat(rescanned.Items)
                .ToList();

            var byId = items.ToDictionary(i => i.Id, StringComparer.Ordinal);

            _snapshot = baseSnapshot with
            {
                ScannedAtUtc = now,
                ScanDurationMs = sw.ElapsedMilliseconds,
                Volumes = volumes,
                UserBins = userBins,
                Items = items,
                ItemsById = byId
            };

            return _snapshot;
        }
    }

    public void RemoveItemsFromCache(IEnumerable<string> removedIds)
    {
        var removeSet = removedIds.ToHashSet(StringComparer.Ordinal);
        if (removeSet.Count == 0) return;

        lock (_lock)
        {
            if (_snapshot is null) return;

            var remainingItems = _snapshot.Items.Where(i => !removeSet.Contains(i.Id)).ToList();
            var byId = remainingItems.ToDictionary(i => i.Id, StringComparer.Ordinal);

            var volumeStats = remainingItems
                .GroupBy(i => i.VolumeRoot, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => (Count: g.Count(), Size: g.Sum(x => x.SizeBytes)), StringComparer.OrdinalIgnoreCase);

            var userStats = remainingItems
                .GroupBy(i => (i.VolumeRoot.ToUpperInvariant(), i.Sid.ToUpperInvariant()))
                .ToDictionary(g => g.Key, g => (Count: g.Count(), Size: g.Sum(x => x.SizeBytes)));

            var updatedVolumes = _snapshot.Volumes.Select(v =>
            {
                var st = volumeStats.GetValueOrDefault(v.RootPath);
                return v with { ItemCount = st.Count, TotalRecycleSizeBytes = st.Size };
            }).ToList();

            var updatedUserBins = _snapshot.UserBins.Select(u =>
            {
                var st = userStats.GetValueOrDefault((u.VolumeRoot.ToUpperInvariant(), u.Sid.ToUpperInvariant()));
                return u with { ItemCount = st.Count, TotalSizeBytes = st.Size };
            }).ToList();

            _snapshot = _snapshot with
            {
                Volumes = updatedVolumes,
                UserBins = updatedUserBins,
                Items = remainingItems,
                ItemsById = byId
            };
        }
    }

    public void UpdateMeasuredDiskUsage(string itemId, long actualBytes, int childCount)
    {
        lock (_lock)
        {
            if (_snapshot is null) return;
            if (_snapshot.ItemsById.TryGetValue(itemId, out var item))
            {
                item.ActualDiskSizeBytes = actualBytes;
                item.ChildItemCount = childCount;
            }
        }
    }

    private (VolumeInfo Volume, List<UserBinInfo> UserBins, List<RecycleItem> Items) ScanSingleVolume(
        VolumeDescriptor desc, DateTimeOffset scannedAtUtc)
    {
        var rootPath = PathSafety.NormalizeRootPath(desc.RootPath);
        var recycleBinPath = Path.Combine(rootPath, "$Recycle.Bin");
        var userBins = new List<UserBinInfo>();
        var items = new List<RecycleItem>();

        if (!desc.IsReady)
        {
            return (new VolumeInfo
            {
                RootPath = rootPath,
                VolumeLabel = desc.VolumeLabel,
                DriveType = desc.DriveType,
                FileSystem = desc.FileSystem,
                TotalSizeBytes = desc.TotalSizeBytes,
                AvailableFreeSpaceBytes = desc.AvailableFreeSpaceBytes,
                IsReady = false,
                RecycleBinExists = false,
                RecycleBinAccessible = false,
                AccessError = "卷未就绪。",
                RecycleBinPath = recycleBinPath,
                LastScannedAtUtc = scannedAtUtc
            }, userBins, items);
        }

        var longRecycleBin = PathSafety.ToLongPath(recycleBinPath);
        bool exists = Directory.Exists(longRecycleBin);
        if (!exists)
        {
            return (new VolumeInfo
            {
                RootPath = rootPath,
                VolumeLabel = desc.VolumeLabel,
                DriveType = desc.DriveType,
                FileSystem = desc.FileSystem,
                TotalSizeBytes = desc.TotalSizeBytes,
                AvailableFreeSpaceBytes = desc.AvailableFreeSpaceBytes,
                IsReady = true,
                RecycleBinExists = false,
                RecycleBinAccessible = true,
                RecycleBinPath = recycleBinPath,
                LastScannedAtUtc = scannedAtUtc
            }, userBins, items);
        }

        string[] sidDirs;
        try
        {
            sidDirs = Directory.GetDirectories(longRecycleBin);
        }
        catch (Exception ex)
        {
            return (new VolumeInfo
            {
                RootPath = rootPath,
                VolumeLabel = desc.VolumeLabel,
                DriveType = desc.DriveType,
                FileSystem = desc.FileSystem,
                TotalSizeBytes = desc.TotalSizeBytes,
                AvailableFreeSpaceBytes = desc.AvailableFreeSpaceBytes,
                IsReady = true,
                RecycleBinExists = true,
                RecycleBinAccessible = false,
                AccessError = $"无法枚举 $Recycle.Bin: {ex.Message}",
                RecycleBinPath = recycleBinPath,
                LastScannedAtUtc = scannedAtUtc
            }, userBins, items);
        }

        foreach (var rawSidDir in sidDirs)
        {
            var cleanSidDir = PathSafety.StripLongPathPrefix(rawSidDir);
            var sid = Path.GetFileName(cleanSidDir);
            if (string.IsNullOrWhiteSpace(sid))
                continue;

            var (accountName, isResolved) = _sidResolver.ResolveSid(sid);
            var (userBin, binItems) = ScanUserSidDirectory(
                rootPath, desc.FileSystem, sid, accountName, isResolved, cleanSidDir);

            userBins.Add(userBin);
            items.AddRange(binItems);
        }

        var volumeInfo = new VolumeInfo
        {
            RootPath = rootPath,
            VolumeLabel = desc.VolumeLabel,
            DriveType = desc.DriveType,
            FileSystem = desc.FileSystem,
            TotalSizeBytes = desc.TotalSizeBytes,
            AvailableFreeSpaceBytes = desc.AvailableFreeSpaceBytes,
            IsReady = true,
            RecycleBinExists = true,
            RecycleBinAccessible = true,
            RecycleBinPath = recycleBinPath,
            ItemCount = items.Count,
            TotalRecycleSizeBytes = items.Sum(i => i.SizeBytes),
            UserBinCount = userBins.Count,
            LastScannedAtUtc = scannedAtUtc
        };

        return (volumeInfo, userBins, items);
    }

    private static (UserBinInfo UserBin, List<RecycleItem> Items) ScanUserSidDirectory(
        string volumeRoot,
        string fileSystem,
        string sid,
        string? accountName,
        bool isResolved,
        string sidDirPath)
    {
        var items = new List<RecycleItem>();
        var longSidDir = PathSafety.ToLongPath(sidDirPath);

        string[] entries;
        try
        {
            entries = Directory.GetFileSystemEntries(longSidDir);
        }
        catch (UnauthorizedAccessException)
        {
            return (new UserBinInfo
            {
                VolumeRoot = volumeRoot,
                Sid = sid,
                AccountName = accountName,
                IsResolved = isResolved,
                IsAccessible = false,
                AccessError = "权限不足（需要管理员权限或该用户访问权限）。",
                BinPath = sidDirPath
            }, items);
        }
        catch (Exception ex)
        {
            return (new UserBinInfo
            {
                VolumeRoot = volumeRoot,
                Sid = sid,
                AccountName = accountName,
                IsResolved = isResolved,
                IsAccessible = false,
                AccessError = $"读取目录失败: {ex.Message}",
                BinPath = sidDirPath
            }, items);
        }

        var iFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var rEntries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawEntry in entries)
        {
            var cleanEntry = PathSafety.StripLongPathPrefix(rawEntry);
            var fileName = Path.GetFileName(cleanEntry);
            if (fileName.Length <= 2 || fileName[0] != '$')
                continue;

            var prefixChar = char.ToUpperInvariant(fileName[1]);
            var key = fileName[2..];

            if (prefixChar == 'I')
            {
                iFiles[key] = cleanEntry;
            }
            else if (prefixChar == 'R')
            {
                rEntries[key] = cleanEntry;
            }
        }

        var allKeys = new HashSet<string>(iFiles.Keys, StringComparer.OrdinalIgnoreCase);
        allKeys.UnionWith(rEntries.Keys);

        foreach (var key in allKeys)
        {
            bool hasI = iFiles.TryGetValue(key, out var iPath);
            bool hasR = rEntries.TryGetValue(key, out var rPath);

            NativeIFileMetadata? meta = hasI ? IFileParser.ParseFile(iPath!) : null;

            EntryType entryType = EntryType.Unknown;
            bool isReparse = false;
            DateTimeOffset? rLastWriteUtc = null;
            long rFileDiskSize = 0;

            if (hasR && rPath is not null)
            {
                var rLong = PathSafety.ToLongPath(rPath);
                if (PathSafety.TryGetAttributes(rLong, out var attr))
                {
                    isReparse = attr.HasFlag(FileAttributes.ReparsePoint);
                    if (attr.HasFlag(FileAttributes.Directory))
                    {
                        entryType = EntryType.Directory;
                        try
                        {
                            rLastWriteUtc = new DateTimeOffset(Directory.GetLastWriteTimeUtc(rLong), TimeSpan.Zero);
                        }
                        catch { }
                    }
                    else
                    {
                        entryType = EntryType.File;
                        try
                        {
                            var fi = new FileInfo(rLong);
                            rFileDiskSize = fi.Length;
                            rLastWriteUtc = new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero);
                        }
                        catch { }
                    }
                }
            }

            ItemHealthStatus health;
            if (hasI && hasR)
            {
                health = meta is { IsValid: true } ? ItemHealthStatus.Normal : ItemHealthStatus.CorruptedI;
            }
            else if (hasI && !hasR)
            {
                health = meta is { IsValid: true } ? ItemHealthStatus.OrphanI : ItemHealthStatus.CorruptedI;
            }
            else
            {
                health = ItemHealthStatus.OrphanR;
            }

            string originalPath = "";
            string originalName = "";
            string originalDir = "";

            if (meta is { IsValid: true } && !string.IsNullOrWhiteSpace(meta.OriginalPath))
            {
                originalPath = meta.OriginalPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (originalPath.Length == 2 && originalPath[1] == ':')
                    originalPath += Path.DirectorySeparatorChar;

                originalName = Path.GetFileName(originalPath);
                if (string.IsNullOrEmpty(originalName))
                    originalName = originalPath;
                originalDir = Path.GetDirectoryName(originalPath) ?? "";
            }
            else if (hasR && rPath is not null)
            {
                originalName = Path.GetFileName(rPath);
            }
            else if (hasI && iPath is not null)
            {
                originalName = Path.GetFileName(iPath);
            }

            // Infer entry type for orphan_i when $R is missing
            if (entryType == EntryType.Unknown && !string.IsNullOrEmpty(originalName))
            {
                entryType = string.IsNullOrEmpty(Path.GetExtension(originalName))
                    ? EntryType.Unknown
                    : EntryType.File;
            }

            string extension = "";
            if (entryType != EntryType.Directory)
            {
                var extSource = !string.IsNullOrEmpty(originalName) ? originalName : key;
                extension = Path.GetExtension(extSource).ToLowerInvariant();
            }

            long sizeBytes;
            if (meta is { IsValid: true })
            {
                sizeBytes = meta.OriginalSizeBytes;
                // If $I recorded 0 for a single file but $R has real bytes, prefer actual size for files
                if (sizeBytes == 0 && entryType == EntryType.File && rFileDiskSize > 0)
                {
                    sizeBytes = rFileDiskSize;
                }
            }
            else
            {
                sizeBytes = rFileDiskSize;
            }

            DateTimeOffset? deletedAtUtc = meta is { IsValid: true } ? meta.DeletedAtUtc : rLastWriteUtc;

            var id = ComputeItemId(volumeRoot, sid, key);

            items.Add(new RecycleItem
            {
                Id = id,
                VolumeRoot = volumeRoot,
                FileSystem = fileSystem,
                Sid = sid,
                AccountName = accountName,
                IsSidResolved = isResolved,
                RecycleKey = key,
                HealthStatus = health,
                EntryType = entryType,
                IFileVersion = meta?.Version,
                OriginalName = originalName,
                OriginalPath = originalPath,
                OriginalDirectory = originalDir,
                Extension = extension,
                SizeBytes = sizeBytes,
                ActualDiskSizeBytes = entryType == EntryType.File && hasR ? rFileDiskSize : null,
                DeletedAtUtc = deletedAtUtc,
                HasIFile = hasI,
                IFilePath = iPath,
                HasRFile = hasR,
                RFilePath = rPath,
                IsReparsePoint = isReparse,
                RFileLastWriteUtc = rLastWriteUtc,
                NativeMetadata = meta
            });
        }

        var userBin = new UserBinInfo
        {
            VolumeRoot = volumeRoot,
            Sid = sid,
            AccountName = accountName,
            IsResolved = isResolved,
            IsAccessible = true,
            BinPath = sidDirPath,
            ItemCount = items.Count,
            TotalSizeBytes = items.Sum(i => i.SizeBytes)
        };

        return (userBin, items);
    }

    public static string ComputeItemId(string volumeRoot, string sid, string recycleKey)
    {
        var canonical = $"{volumeRoot.ToUpperInvariant()}|{sid.ToUpperInvariant()}|{recycleKey.ToUpperInvariant()}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(hash[..12]).ToLowerInvariant();
    }
}
