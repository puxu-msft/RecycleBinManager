using System.Buffers;
using System.Diagnostics;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using RecycleBinManager.Server.Models;

namespace RecycleBinManager.Server.Services;

public sealed class RecycleBinScanner
{
    private static readonly EnumerationOptions BinEnumerationOptions = new()
    {
        AttributesToSkip = 0,
        IgnoreInaccessible = false,
        RecurseSubdirectories = false
    };

    private sealed class VolumeSidPairComparer : IEqualityComparer<(string VolumeRoot, string Sid)>
    {
        public static readonly VolumeSidPairComparer Instance = new();

        public bool Equals((string VolumeRoot, string Sid) x, (string VolumeRoot, string Sid) y) =>
            StringComparer.OrdinalIgnoreCase.Equals(x.VolumeRoot, y.VolumeRoot) &&
            StringComparer.OrdinalIgnoreCase.Equals(x.Sid, y.Sid);

        public int GetHashCode((string VolumeRoot, string Sid) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.VolumeRoot),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Sid));
    }

    private struct RawPairEntry
    {
        public string? IFilePath;
        public string? IFileLongPath;
        public string? RFilePath;
        public FileAttributes RAttributes;
        public long RLength;
        public DateTimeOffset RLastWriteUtc;
        public bool HasI;
        public bool HasR;
    }

    private readonly IVolumeEnumerator _volumeEnumerator;
    private readonly ISidResolver _sidResolver;
    private readonly object _lock = new();
    private readonly object _scanGate = new();
    private ScanSnapshot? _snapshot;

    public RecycleBinScanner(IVolumeEnumerator volumeEnumerator, ISidResolver sidResolver)
    {
        _volumeEnumerator = volumeEnumerator;
        _sidResolver = sidResolver;
    }

    public ScanSnapshot GetOrScanSnapshot()
    {
        var existing = Volatile.Read(ref _snapshot);
        if (existing is not null)
            return existing;

        lock (_scanGate)
        {
            existing = Volatile.Read(ref _snapshot);
            if (existing is not null)
                return existing;

            return RefreshAll();
        }
    }

    public ScanSnapshot RefreshAll()
    {
        var sw = Stopwatch.StartNew();
        var descriptors = _volumeEnumerator.EnumerateVolumes();
        var now = DateTimeOffset.UtcNow;

        var volumeResults = new (VolumeInfo Volume, List<UserBinInfo> UserBins, List<RecycleItem> Items)[descriptors.Count];

        if (descriptors.Count == 1)
        {
            volumeResults[0] = ScanSingleVolume(descriptors[0], now);
        }
        else if (descriptors.Count > 1)
        {
            Parallel.For(0, descriptors.Count, i =>
            {
                volumeResults[i] = ScanSingleVolume(descriptors[i], now);
            });
        }

        Array.Sort(volumeResults, static (a, b) =>
            StringComparer.OrdinalIgnoreCase.Compare(a.Volume.RootPath, b.Volume.RootPath));

        int totalUserBins = 0;
        int totalItems = 0;
        for (int i = 0; i < volumeResults.Length; i++)
        {
            totalUserBins += volumeResults[i].UserBins.Count;
            totalItems += volumeResults[i].Items.Count;
        }

        var volumes = new List<VolumeInfo>(volumeResults.Length);
        var userBins = new List<UserBinInfo>(totalUserBins);
        var items = new List<RecycleItem>(totalItems);
        var byId = new Dictionary<string, RecycleItem>(totalItems, StringComparer.Ordinal);

        for (int i = 0; i < volumeResults.Length; i++)
        {
            var res = volumeResults[i];
            volumes.Add(res.Volume);
            userBins.AddRange(res.UserBins);
            items.AddRange(res.Items);
            foreach (var item in res.Items)
            {
                byId[item.Id] = item;
            }
        }

        userBins.Sort(static (a, b) =>
        {
            int cmp = StringComparer.OrdinalIgnoreCase.Compare(a.VolumeRoot, b.VolumeRoot);
            return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.Sid, b.Sid);
        });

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
            Volatile.Write(ref _snapshot, snapshot);
        }

        return snapshot;
    }

    public ScanSnapshot RefreshVolume(string volumeRoot)
    {
        var normalizedTarget = PathSafety.NormalizeRootPath(volumeRoot);
        var current = GetOrScanSnapshot();
        var descriptors = _volumeEnumerator.EnumerateVolumes();
        VolumeDescriptor? targetDesc = null;
        for (int i = 0; i < descriptors.Count; i++)
        {
            if (string.Equals(PathSafety.NormalizeRootPath(descriptors[i].RootPath), normalizedTarget, StringComparison.OrdinalIgnoreCase))
            {
                targetDesc = descriptors[i];
                break;
            }
        }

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

            var volumes = new List<VolumeInfo>(baseSnapshot.Volumes.Count + 1);
            foreach (var v in baseSnapshot.Volumes)
            {
                if (!string.Equals(v.RootPath, normalizedTarget, StringComparison.OrdinalIgnoreCase))
                    volumes.Add(v);
            }
            volumes.Add(rescanned.Volume);
            volumes.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.RootPath, b.RootPath));

            var userBins = new List<UserBinInfo>(baseSnapshot.UserBins.Count + rescanned.UserBins.Count);
            foreach (var u in baseSnapshot.UserBins)
            {
                if (!string.Equals(u.VolumeRoot, normalizedTarget, StringComparison.OrdinalIgnoreCase))
                    userBins.Add(u);
            }
            userBins.AddRange(rescanned.UserBins);
            userBins.Sort(static (a, b) =>
            {
                int cmp = StringComparer.OrdinalIgnoreCase.Compare(a.VolumeRoot, b.VolumeRoot);
                return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.Sid, b.Sid);
            });

            int estimatedItems = baseSnapshot.Items.Count + rescanned.Items.Count;
            var items = new List<RecycleItem>(estimatedItems);
            var byId = new Dictionary<string, RecycleItem>(estimatedItems, StringComparer.Ordinal);
            foreach (var item in baseSnapshot.Items)
            {
                if (!string.Equals(item.VolumeRoot, normalizedTarget, StringComparison.OrdinalIgnoreCase))
                {
                    items.Add(item);
                    byId[item.Id] = item;
                }
            }
            foreach (var item in rescanned.Items)
            {
                items.Add(item);
                byId[item.Id] = item;
            }

            var updated = baseSnapshot with
            {
                ScannedAtUtc = now,
                ScanDurationMs = sw.ElapsedMilliseconds,
                Volumes = volumes,
                UserBins = userBins,
                Items = items,
                ItemsById = byId
            };
            Volatile.Write(ref _snapshot, updated);
            return updated;
        }
    }

    public void RemoveItemsFromCache(IEnumerable<string> removedIds)
    {
        if (removedIds is ICollection<string> col && col.Count == 0)
            return;

        var removeSet = removedIds as HashSet<string>;
        if (removeSet is null || !Equals(removeSet.Comparer, StringComparer.Ordinal))
        {
            removeSet = new HashSet<string>(removedIds, StringComparer.Ordinal);
        }
        if (removeSet.Count == 0) return;

        lock (_lock)
        {
            if (_snapshot is null) return;

            var existingById = _snapshot.ItemsById;
            var volDeltas = new Dictionary<string, (int Count, long Size)>(StringComparer.OrdinalIgnoreCase);
            var userDeltas = new Dictionary<(string VolumeRoot, string Sid), (int Count, long Size)>(VolumeSidPairComparer.Instance);
            int actualRemovedCount = 0;

            foreach (var id in removeSet)
            {
                if (!existingById.TryGetValue(id, out var removed))
                    continue;

                actualRemovedCount++;

                ref var volDelta = ref CollectionsMarshal.GetValueRefOrAddDefault(volDeltas, removed.VolumeRoot, out _);
                volDelta.Count++;
                volDelta.Size += removed.SizeBytes;

                ref var userDelta = ref CollectionsMarshal.GetValueRefOrAddDefault(userDeltas, (removed.VolumeRoot, removed.Sid), out _);
                userDelta.Count++;
                userDelta.Size += removed.SizeBytes;
            }

            if (actualRemovedCount == 0) return;

            int remainingCount = Math.Max(0, _snapshot.Items.Count - actualRemovedCount);
            var remainingItems = new List<RecycleItem>(remainingCount);
            var byId = new Dictionary<string, RecycleItem>(remainingCount, StringComparer.Ordinal);

            foreach (var item in _snapshot.Items)
            {
                if (!removeSet.Contains(item.Id))
                {
                    remainingItems.Add(item);
                    byId[item.Id] = item;
                }
            }

            var updatedVolumes = new List<VolumeInfo>(_snapshot.Volumes.Count);
            foreach (var v in _snapshot.Volumes)
            {
                if (volDeltas.TryGetValue(v.RootPath, out var delta))
                {
                    updatedVolumes.Add(v with
                    {
                        ItemCount = Math.Max(0, v.ItemCount - delta.Count),
                        TotalRecycleSizeBytes = Math.Max(0L, v.TotalRecycleSizeBytes - delta.Size)
                    });
                }
                else
                {
                    updatedVolumes.Add(v);
                }
            }

            var updatedUserBins = new List<UserBinInfo>(_snapshot.UserBins.Count);
            foreach (var u in _snapshot.UserBins)
            {
                if (userDeltas.TryGetValue((u.VolumeRoot, u.Sid), out var delta))
                {
                    updatedUserBins.Add(u with
                    {
                        ItemCount = Math.Max(0, u.ItemCount - delta.Count),
                        TotalSizeBytes = Math.Max(0L, u.TotalSizeBytes - delta.Size)
                    });
                }
                else
                {
                    updatedUserBins.Add(u);
                }
            }

            var updated = _snapshot with
            {
                Volumes = updatedVolumes,
                UserBins = updatedUserBins,
                Items = remainingItems,
                ItemsById = byId
            };
            Volatile.Write(ref _snapshot, updated);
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

        long volumeTotalBytes = 0;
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
            volumeTotalBytes += userBin.TotalSizeBytes;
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
            TotalRecycleSizeBytes = volumeTotalBytes,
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
        var longSidDir = PathSafety.ToLongPath(sidDirPath);
        string sidDirWithSep = sidDirPath.EndsWith(Path.DirectorySeparatorChar)
            ? sidDirPath
            : sidDirPath + Path.DirectorySeparatorChar;
        string longSidDirWithSep = longSidDir.EndsWith(Path.DirectorySeparatorChar)
            ? longSidDir
            : longSidDir + Path.DirectorySeparatorChar;

        var pairs = new Dictionary<string, RawPairEntry>(StringComparer.OrdinalIgnoreCase);
        var pairsLookup = pairs.GetAlternateLookup<ReadOnlySpan<char>>();

        try
        {
            var enumerable = new FileSystemEnumerable<bool>(
                longSidDir,
                (ref FileSystemEntry entry) =>
                {
                    var fileName = entry.FileName;
                    char second = fileName[1];
                    bool isI = second is 'I' or 'i';
                    var keySpan = fileName[2..];

                    ref var pair = ref CollectionsMarshal.GetValueRefOrAddDefault(pairsLookup, keySpan, out _);
                    if (isI)
                    {
                        pair.HasI = true;
                        pair.IFilePath = string.Concat(sidDirWithSep.AsSpan(), fileName);
                        pair.IFileLongPath = string.Concat(longSidDirWithSep.AsSpan(), fileName);
                    }
                    else
                    {
                        pair.HasR = true;
                        pair.RFilePath = string.Concat(sidDirWithSep.AsSpan(), fileName);
                        pair.RAttributes = entry.Attributes;
                        pair.RLength = entry.Length;
                        pair.RLastWriteUtc = entry.LastWriteTimeUtc;
                    }
                    return false;
                },
                BinEnumerationOptions)
            {
                ShouldIncludePredicate = static (ref FileSystemEntry entry) =>
                {
                    var fileName = entry.FileName;
                    return fileName.Length > 2 && fileName[0] == '$' && fileName[1] is 'I' or 'i' or 'R' or 'r';
                }
            };

            foreach (var _ in enumerable)
            {
            }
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
            }, []);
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
            }, []);
        }

        var items = new List<RecycleItem>(pairs.Count);
        var upperIdPrefix = $"{volumeRoot.ToUpperInvariant()}|{sid.ToUpperInvariant()}|";
        long userTotalBytes = 0;

        foreach (var (key, pair) in pairs)
        {
            bool hasI = pair.HasI;
            bool hasR = pair.HasR;
            string? iPath = pair.IFilePath;
            string? rPath = pair.RFilePath;

            NativeIFileMetadata? meta = hasI ? IFileParser.ParseLongPathFile(pair.IFileLongPath!) : null;

            EntryType entryType = EntryType.Unknown;
            bool isReparse = false;
            DateTimeOffset? rLastWriteUtc = null;
            long rFileDiskSize = 0;

            if (hasR && rPath is not null)
            {
                var attr = pair.RAttributes;
                isReparse = attr.HasFlag(FileAttributes.ReparsePoint);
                rLastWriteUtc = pair.RLastWriteUtc;
                if (attr.HasFlag(FileAttributes.Directory))
                {
                    entryType = EntryType.Directory;
                }
                else
                {
                    entryType = EntryType.File;
                    rFileDiskSize = pair.RLength;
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
                entryType = Path.GetExtension(originalName.AsSpan()).IsEmpty
                    ? EntryType.Unknown
                    : EntryType.File;
            }

            string extension = "";
            if (entryType != EntryType.Directory)
            {
                var extSource = !string.IsNullOrEmpty(originalName) ? originalName : key;
                var extSpan = Path.GetExtension(extSource.AsSpan());
                if (!extSpan.IsEmpty)
                {
                    extension = ToLowerExtension(extSpan);
                }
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
            var id = ComputeItemIdWithUpperPrefix(upperIdPrefix, key);
            userTotalBytes += sizeBytes;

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
            TotalSizeBytes = userTotalBytes
        };

        return (userBin, items);
    }

    public static string ComputeItemId(string volumeRoot, string sid, string recycleKey)
    {
        return ComputeItemIdCore(volumeRoot.AsSpan(), sid.AsSpan(), recycleKey.AsSpan(), prefixAlreadyUpper: false);
    }

    private static string ComputeItemIdWithUpperPrefix(string upperPrefixWithPipe, string recycleKey)
    {
        return ComputeItemIdCore(upperPrefixWithPipe.AsSpan(), ReadOnlySpan<char>.Empty, recycleKey.AsSpan(), prefixAlreadyUpper: true);
    }

    private static string ComputeItemIdCore(
        ReadOnlySpan<char> part1,
        ReadOnlySpan<char> part2,
        ReadOnlySpan<char> part3,
        bool prefixAlreadyUpper)
    {
        int totalChars = prefixAlreadyUpper
            ? part1.Length + part3.Length
            : part1.Length + 1 + part2.Length + 1 + part3.Length;

        char[]? rentedChars = null;
        Span<char> charBuf = totalChars <= 256
            ? stackalloc char[totalChars]
            : (rentedChars = ArrayPool<char>.Shared.Rent(totalChars)).AsSpan(0, totalChars);

        byte[]? rentedBytes = null;
        try
        {
            int pos = 0;
            if (prefixAlreadyUpper)
            {
                part1.CopyTo(charBuf);
                pos = part1.Length;
            }
            else
            {
                part1.ToUpperInvariant(charBuf[..part1.Length]);
                pos = part1.Length;
                charBuf[pos++] = '|';
                part2.ToUpperInvariant(charBuf.Slice(pos, part2.Length));
                pos += part2.Length;
                charBuf[pos++] = '|';
            }

            part3.ToUpperInvariant(charBuf.Slice(pos, part3.Length));

            int maxBytes = Encoding.UTF8.GetMaxByteCount(totalChars);
            Span<byte> utf8Buf = maxBytes <= 512
                ? stackalloc byte[maxBytes]
                : (rentedBytes = ArrayPool<byte>.Shared.Rent(maxBytes)).AsSpan(0, maxBytes);

            int written = Encoding.UTF8.GetBytes(charBuf, utf8Buf);
            Span<byte> hash = stackalloc byte[32];
            SHA256.HashData(utf8Buf[..written], hash);
            return Convert.ToHexStringLower(hash[..12]);
        }
        finally
        {
            if (rentedBytes is not null) ArrayPool<byte>.Shared.Return(rentedBytes);
            if (rentedChars is not null) ArrayPool<char>.Shared.Return(rentedChars);
        }
    }

    private static string ToLowerExtension(ReadOnlySpan<char> extSpan)
    {
        if (extSpan.Length <= 32)
        {
            Span<char> lower = stackalloc char[extSpan.Length];
            extSpan.ToLowerInvariant(lower);
            return new string(lower);
        }

        return new string(extSpan).ToLowerInvariant();
    }
}
