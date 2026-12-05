using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using RecycleBinManager.Server.Models;

namespace RecycleBinManager.Server.Services;

public sealed class QueryValidationException : Exception
{
    public string Field { get; }

    public QueryValidationException(string field, string message) : base(message)
    {
        Field = field;
    }
}

public static class ItemQueryEngine
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(500);
    private const int MaxCachedRegexes = 64;
    private static readonly ConcurrentDictionary<(string Pattern, bool CaseSensitive), Regex> RegexCache = new();
    private static readonly SearchValues<char> CsvEscapeChars = SearchValues.Create(",\"\r\n");
    private static readonly UTF8Encoding Utf8WithBom = new(encoderShouldEmitUTF8Identifier: true);

    private static readonly JsonSerializerOptions ExportJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public const string NoExtensionSentinel = "(无扩展名)";

    private enum SortField
    {
        DeletedAt,
        OriginalName,
        OriginalPath,
        Volume,
        User,
        Size,
        Extension,
        EntryType,
        HealthStatus,
        RecycleKey,
        IVersion
    }

    private enum SearchTargetKind
    {
        All,
        Name,
        Path,
        RecycleKey
    }

    private readonly record struct ParsedSortCriterion(SortField Field, bool Descending);

    private sealed class RecycleItemComparer(ParsedSortCriterion[] criteria) : IComparer<RecycleItem>
    {
        public int Compare(RecycleItem? x, RecycleItem? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x is null) return -1;
            if (y is null) return 1;

            for (int i = 0; i < criteria.Length; i++)
            {
                var c = criteria[i];
                int cmp = CompareField(x, y, c.Field, c.Descending);
                if (cmp != 0) return cmp;
            }

            return StringComparer.Ordinal.Compare(x.Id, y.Id);
        }

        private static int CompareField(RecycleItem x, RecycleItem y, SortField field, bool desc)
        {
            var a = desc ? y : x;
            var b = desc ? x : y;

            return field switch
            {
                SortField.OriginalName => StringComparer.OrdinalIgnoreCase.Compare(a.OriginalName, b.OriginalName),
                SortField.OriginalPath => StringComparer.OrdinalIgnoreCase.Compare(a.OriginalPath, b.OriginalPath),
                SortField.Volume => StringComparer.OrdinalIgnoreCase.Compare(a.VolumeRoot, b.VolumeRoot),
                SortField.User => StringComparer.OrdinalIgnoreCase.Compare(a.AccountName ?? a.Sid, b.AccountName ?? b.Sid),
                SortField.Size => a.SizeBytes.CompareTo(b.SizeBytes),
                SortField.DeletedAt => CompareDeletedAt(x.DeletedAtUtc, y.DeletedAtUtc, desc),
                SortField.Extension => StringComparer.OrdinalIgnoreCase.Compare(a.Extension, b.Extension),
                SortField.EntryType => ((int)a.EntryType).CompareTo((int)b.EntryType),
                SortField.HealthStatus => ((int)a.HealthStatus).CompareTo((int)b.HealthStatus),
                SortField.RecycleKey => StringComparer.OrdinalIgnoreCase.Compare(a.RecycleKey, b.RecycleKey),
                SortField.IVersion => (a.IFileVersion ?? 0).CompareTo(b.IFileVersion ?? 0),
                _ => CompareDeletedAt(x.DeletedAtUtc, y.DeletedAtUtc, desc)
            };
        }

        private static int CompareDeletedAt(DateTimeOffset? x, DateTimeOffset? y, bool desc)
        {
            var dx = x ?? (desc ? DateTimeOffset.MinValue : DateTimeOffset.MaxValue);
            var dy = y ?? (desc ? DateTimeOffset.MinValue : DateTimeOffset.MaxValue);
            return desc ? dy.CompareTo(dx) : dx.CompareTo(dy);
        }
    }

    private struct VolumeAccum
    {
        public string Key;
        public string FileSystem;
        public int Count;
        public long SizeBytes;
    }

    private struct UserAccum
    {
        public string Sid;
        public string? AccountName;
        public bool IsSidResolved;
        public int Count;
        public long SizeBytes;
    }

    private struct ExtAccum
    {
        public string Key;
        public int Count;
        public long SizeBytes;
    }

    public static List<RecycleItem> Filter(
        IEnumerable<RecycleItem> source,
        ItemFilter? filter,
        DateTimeOffset? nowUtc = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        return FilterIntoList(source, filter, now, out _);
    }

    public static List<RecycleItem> FilterAndSort(
        IEnumerable<RecycleItem> source,
        ItemFilter? filter,
        List<SortCriterion>? sort,
        DateTimeOffset? nowUtc = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var matched = FilterIntoList(source, filter, now, out _);
        SortInPlace(matched, sort);
        return matched;
    }

    public static ItemQueryResponse Query(
        ScanSnapshot snapshot,
        ItemQueryRequest request,
        DateTimeOffset? nowUtc = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var matched = FilterIntoList(snapshot.Items, request.Filter, now, out long totalSize);
        SortInPlace(matched, request.Sort);
        var totalCount = matched.Count;

        var pageSize = Math.Clamp(request.PageSize <= 0 ? 100 : request.PageSize, 1, 2000);
        var totalPages = Math.Max(1, (int)Math.Ceiling(totalCount / (double)pageSize));
        var page = Math.Clamp(request.Page <= 0 ? 1 : request.Page, 1, totalPages);

        int offset = (page - 1) * pageSize;
        int take = Math.Min(pageSize, Math.Max(0, totalCount - offset));
        var pageItems = take > 0 ? matched.GetRange(offset, take) : [];

        return new ItemQueryResponse
        {
            Items = pageItems,
            TotalCount = totalCount,
            TotalSizeBytes = totalSize,
            Page = page,
            PageSize = pageSize,
            TotalPages = totalPages,
            ScannedAtUtc = snapshot.ScannedAtUtc
        };
    }

    public static SelectIdsResponse SelectIds(
        ScanSnapshot snapshot,
        ItemFilter? filter,
        List<SortCriterion>? sort = null,
        DateTimeOffset? nowUtc = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var matched = FilterIntoList(snapshot.Items, filter, now, out long totalSize);
        SortInPlace(matched, sort);

        var ids = new List<string>(matched.Count);
        for (int i = 0; i < matched.Count; i++)
        {
            ids.Add(matched[i].Id);
        }

        return new SelectIdsResponse
        {
            Ids = ids,
            TotalCount = matched.Count,
            TotalSizeBytes = totalSize
        };
    }

    public static StatsResponse ComputeStats(
        IEnumerable<RecycleItem> items,
        int topExtensionsLimit = 12,
        DateTimeOffset? nowUtc = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        long ticks1d = TimeSpan.TicksPerDay;
        long ticks7d = 7L * TimeSpan.TicksPerDay;
        long ticks30d = 30L * TimeSpan.TicksPerDay;
        long ticks90d = 90L * TimeSpan.TicksPerDay;

        var volMap = new Dictionary<string, VolumeAccum>(StringComparer.OrdinalIgnoreCase);
        var userMap = new Dictionary<string, UserAccum>(StringComparer.OrdinalIgnoreCase);
        var extMap = new Dictionary<string, ExtAccum>(StringComparer.OrdinalIgnoreCase);

        Span<int> ageCounts = stackalloc int[6];
        Span<long> ageSizes = stackalloc long[6];
        Span<int> healthCounts = stackalloc int[4];
        Span<long> healthSizes = stackalloc long[4];

        int totalItems = 0;
        long totalSizeBytes = 0;
        int fileCount = 0;
        int directoryCount = 0;

        foreach (var item in items)
        {
            totalItems++;
            long sz = item.SizeBytes;
            totalSizeBytes += sz;

            if (item.EntryType == EntryType.File) fileCount++;
            else if (item.EntryType == EntryType.Directory) directoryCount++;

            int hIdx = (int)item.HealthStatus;
            if ((uint)hIdx < 4)
            {
                healthCounts[hIdx]++;
                healthSizes[hIdx] += sz;
            }

            int ageIdx;
            if (!item.DeletedAtUtc.HasValue)
            {
                ageIdx = 5;
            }
            else
            {
                long deltaTicks = (now - item.DeletedAtUtc.Value).Ticks;
                if (deltaTicks <= ticks1d) ageIdx = 0;
                else if (deltaTicks <= ticks7d) ageIdx = 1;
                else if (deltaTicks <= ticks30d) ageIdx = 2;
                else if (deltaTicks <= ticks90d) ageIdx = 3;
                else ageIdx = 4;
            }
            ageCounts[ageIdx]++;
            ageSizes[ageIdx] += sz;

            ref var vol = ref CollectionsMarshal.GetValueRefOrAddDefault(volMap, item.VolumeRoot, out bool volExists);
            if (!volExists)
            {
                vol.Key = item.VolumeRoot;
                vol.FileSystem = item.FileSystem;
            }
            vol.Count++;
            vol.SizeBytes += sz;

            ref var user = ref CollectionsMarshal.GetValueRefOrAddDefault(userMap, item.Sid, out bool userExists);
            if (!userExists)
            {
                user.Sid = item.Sid;
                user.AccountName = item.AccountName;
                user.IsSidResolved = item.IsSidResolved;
            }
            user.Count++;
            user.SizeBytes += sz;

            if (item.EntryType != EntryType.Directory)
            {
                var extKey = string.IsNullOrEmpty(item.Extension) ? NoExtensionSentinel : item.Extension;
                ref var ext = ref CollectionsMarshal.GetValueRefOrAddDefault(extMap, extKey, out bool extExists);
                if (!extExists)
                {
                    ext.Key = extKey;
                }
                ext.Count++;
                ext.SizeBytes += sz;
            }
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
                SizeBytes = v.SizeBytes
            });
        }
        byVolume.Sort(static (a, b) =>
        {
            int cmp = b.SizeBytes.CompareTo(a.SizeBytes);
            return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.Key, b.Key);
        });

        var byUser = new List<StatBucket>(userMap.Count);
        foreach (var u in userMap.Values)
        {
            byUser.Add(new StatBucket
            {
                Key = u.Sid,
                Label = u.AccountName ?? u.Sid,
                SubLabel = u.IsSidResolved ? u.Sid : "孤立/未解析 SID",
                Count = u.Count,
                SizeBytes = u.SizeBytes
            });
        }
        byUser.Sort(static (a, b) =>
        {
            int cmp = b.SizeBytes.CompareTo(a.SizeBytes);
            return cmp != 0 ? cmp : b.Count.CompareTo(a.Count);
        });

        var allExtensions = new List<StatBucket>(extMap.Count);
        foreach (var e in extMap.Values)
        {
            allExtensions.Add(new StatBucket
            {
                Key = e.Key,
                Label = e.Key,
                Count = e.Count,
                SizeBytes = e.SizeBytes
            });
        }
        allExtensions.Sort(static (a, b) =>
        {
            int cmp = b.SizeBytes.CompareTo(a.SizeBytes);
            return cmp != 0 ? cmp : b.Count.CompareTo(a.Count);
        });
        if (allExtensions.Count > topExtensionsLimit && topExtensionsLimit >= 0)
        {
            allExtensions.RemoveRange(topExtensionsLimit, allExtensions.Count - topExtensionsLimit);
        }

        var byAge = new List<StatBucket>(6)
        {
            new() { Key = "1d", Label = "24 小时内", Count = ageCounts[0], SizeBytes = ageSizes[0] },
            new() { Key = "7d", Label = "1 ~ 7 天", Count = ageCounts[1], SizeBytes = ageSizes[1] },
            new() { Key = "30d", Label = "7 ~ 30 天", Count = ageCounts[2], SizeBytes = ageSizes[2] },
            new() { Key = "90d", Label = "30 ~ 90 天", Count = ageCounts[3], SizeBytes = ageSizes[3] },
            new() { Key = "90d+", Label = "90 天以上", Count = ageCounts[4], SizeBytes = ageSizes[4] },
            new() { Key = "unknown", Label = "未知时间", Count = ageCounts[5], SizeBytes = ageSizes[5] }
        };

        var byHealth = new List<StatBucket>(4)
        {
            new() { Key = "normal", Label = "正常配对 ($I + $R)", Count = healthCounts[(int)ItemHealthStatus.Normal], SizeBytes = healthSizes[(int)ItemHealthStatus.Normal] },
            new() { Key = "orphan_i", Label = "孤立 $I (缺少 $R)", Count = healthCounts[(int)ItemHealthStatus.OrphanI], SizeBytes = healthSizes[(int)ItemHealthStatus.OrphanI] },
            new() { Key = "orphan_r", Label = "孤立 $R (缺少 $I)", Count = healthCounts[(int)ItemHealthStatus.OrphanR], SizeBytes = healthSizes[(int)ItemHealthStatus.OrphanR] },
            new() { Key = "corrupted_i", Label = "损坏 $I", Count = healthCounts[(int)ItemHealthStatus.CorruptedI], SizeBytes = healthSizes[(int)ItemHealthStatus.CorruptedI] }
        };

        return new StatsResponse
        {
            TotalItems = totalItems,
            TotalSizeBytes = totalSizeBytes,
            FileCount = fileCount,
            DirectoryCount = directoryCount,
            NormalCount = healthCounts[(int)ItemHealthStatus.Normal],
            OrphanICount = healthCounts[(int)ItemHealthStatus.OrphanI],
            OrphanRCount = healthCounts[(int)ItemHealthStatus.OrphanR],
            CorruptedICount = healthCounts[(int)ItemHealthStatus.CorruptedI],
            ByVolume = byVolume,
            ByUser = byUser,
            TopExtensions = allExtensions,
            ByAge = byAge,
            ByHealth = byHealth
        };
    }

    public static void WriteCsvToStream(IReadOnlyList<RecycleItem> items, Stream destination)
    {
        using var sw = new StreamWriter(destination, Utf8WithBom, bufferSize: 16384, leaveOpen: true);
        WriteCsvHeader(sw);

        Span<char> numBuf = stackalloc char[32];
        Span<char> dateBuf = stackalloc char[40];

        for (int i = 0; i < items.Count; i++)
        {
            WriteCsvRow(sw, items[i], numBuf, dateBuf);
        }

        sw.Flush();
    }

    public static async Task WriteCsvToStreamAsync(
        IReadOnlyList<RecycleItem> items,
        Stream destination,
        CancellationToken cancellationToken = default)
    {
        const int flushThresholdBytes = 16384;
        using var chunk = new MemoryStream(flushThresholdBytes * 2);
        using var sw = new StreamWriter(chunk, Utf8WithBom, bufferSize: 8192, leaveOpen: true);

        WriteCsvHeader(sw);
        var numBuf = new char[32];
        var dateBuf = new char[40];

        for (int i = 0; i < items.Count; i++)
        {
            WriteCsvRow(sw, items[i], numBuf, dateBuf);
            if (chunk.Position >= flushThresholdBytes)
            {
                sw.Flush();
                await destination.WriteAsync(chunk.GetBuffer().AsMemory(0, (int)chunk.Position), cancellationToken);
                chunk.SetLength(0);
            }
        }

        sw.Flush();
        if (chunk.Position > 0)
        {
            await destination.WriteAsync(chunk.GetBuffer().AsMemory(0, (int)chunk.Position), cancellationToken);
        }
    }

    private static void WriteCsvHeader(StreamWriter sw)
    {
        sw.WriteLine("ID,卷,文件系统,用户,SID,原生状态,类型,$I版本,原始名称,原始路径,扩展名,大小(字节),删除时间(UTC),$I键,$I路径,$R路径,解析错误");
    }

    private static void WriteCsvRow(StreamWriter sw, RecycleItem item, Span<char> numBuf, Span<char> dateBuf)
    {
        WriteCsvField(sw, item.Id); sw.Write(',');
        WriteCsvField(sw, item.VolumeRoot); sw.Write(',');
        WriteCsvField(sw, item.FileSystem); sw.Write(',');
        WriteCsvField(sw, item.AccountName); sw.Write(',');
        WriteCsvField(sw, item.Sid); sw.Write(',');
        sw.Write(HealthStatusToString(item.HealthStatus)); sw.Write(',');
        sw.Write(EntryTypeToString(item.EntryType)); sw.Write(',');
        if (item.IFileVersion.HasValue && item.IFileVersion.Value.TryFormat(numBuf, out int vLen, provider: CultureInfo.InvariantCulture))
            sw.Write(numBuf[..vLen]);
        sw.Write(',');
        WriteCsvField(sw, item.OriginalName); sw.Write(',');
        WriteCsvField(sw, item.OriginalPath); sw.Write(',');
        WriteCsvField(sw, item.Extension); sw.Write(',');
        if (item.SizeBytes.TryFormat(numBuf, out int sLen, provider: CultureInfo.InvariantCulture))
            sw.Write(numBuf[..sLen]);
        sw.Write(',');
        if (item.DeletedAtUtc.HasValue && item.DeletedAtUtc.Value.TryFormat(dateBuf, out int dLen, "O", CultureInfo.InvariantCulture))
            sw.Write(dateBuf[..dLen]);
        sw.Write(',');
        WriteCsvField(sw, item.RecycleKey); sw.Write(',');
        WriteCsvField(sw, item.IFilePath); sw.Write(',');
        WriteCsvField(sw, item.RFilePath); sw.Write(',');
        WriteCsvField(sw, item.NativeMetadata?.ParseError);
        sw.WriteLine();
    }

    public static byte[] ExportCsv(IReadOnlyList<RecycleItem> items)
    {
        int estimatedCapacity = (int)Math.Min((long)items.Count * 220 + 512, 32L * 1024 * 1024);
        using var ms = new MemoryStream(estimatedCapacity);
        WriteCsvToStream(items, ms);
        return ms.ToArray();
    }

    public static Task WriteJsonToStreamAsync(
        IReadOnlyList<RecycleItem> items,
        Stream destination,
        CancellationToken cancellationToken = default)
    {
        return JsonSerializer.SerializeAsync(destination, items, ExportJsonOptions, cancellationToken);
    }

    public static byte[] ExportJson(IReadOnlyList<RecycleItem> items)
    {
        return JsonSerializer.SerializeToUtf8Bytes(items, ExportJsonOptions);
    }

    private static void WriteCsvField(StreamWriter writer, string? value)
    {
        if (string.IsNullOrEmpty(value)) return;
        var span = value.AsSpan();
        if (span.IndexOfAny(CsvEscapeChars) < 0)
        {
            writer.Write(span);
            return;
        }

        writer.Write('"');
        int start = 0;
        while (start < span.Length)
        {
            int quoteRel = span[start..].IndexOf('"');
            if (quoteRel < 0)
            {
                writer.Write(span[start..]);
                break;
            }
            if (quoteRel > 0)
            {
                writer.Write(span.Slice(start, quoteRel));
            }
            writer.Write("\"\"");
            start += quoteRel + 1;
        }
        writer.Write('"');
    }

    private static List<RecycleItem> FilterIntoList(
        IEnumerable<RecycleItem> source,
        ItemFilter? filter,
        DateTimeOffset nowUtc,
        out long totalSizeBytes)
    {
        totalSizeBytes = 0;

        if (filter is null)
        {
            int cap = source is ICollection<RecycleItem> c ? c.Count : 0;
            var all = new List<RecycleItem>(cap);
            foreach (var item in source)
            {
                all.Add(item);
                totalSizeBytes += item.SizeBytes;
            }
            return all;
        }

        HashSet<string>? volumes = ToNormalizedSet(filter.Volumes, PathSafety.NormalizeRootPath);
        HashSet<string>? sids = ToNormalizedSet(filter.Sids, static s => s.Trim());
        HashSet<string>? fileSystems = ToNormalizedSet(filter.FileSystems, static s => s.Trim());
        int entryTypeMask = BuildEntryTypeMask(filter.EntryTypes);
        int healthMask = BuildHealthStatusMask(filter.HealthStatuses);
        HashSet<int>? iVersions = filter.IVersions is { Count: > 0 } ? filter.IVersions.ToHashSet() : null;
        HashSet<string>? includeExts = ToNormalizedSet(filter.IncludeExtensions, NormalizeExtensionFilter);
        HashSet<string>? excludeExts = ToNormalizedSet(filter.ExcludeExtensions, NormalizeExtensionFilter);

        Regex? searchRegex = null;
        string? searchLiteral = null;
        var comparison = filter.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

        if (!string.IsNullOrWhiteSpace(filter.Search))
        {
            if (filter.UseRegex)
            {
                searchRegex = GetOrCreateRegex(filter.Search, filter.CaseSensitive);
            }
            else
            {
                searchLiteral = filter.Search;
            }
        }

        DateTimeOffset? effectiveAfter = filter.DeletedAfterUtc;
        if (filter.DeletedWithinDays is > 0)
        {
            var withinThreshold = nowUtc.AddDays(-filter.DeletedWithinDays.Value);
            effectiveAfter = effectiveAfter.HasValue && effectiveAfter.Value > withinThreshold
                ? effectiveAfter
                : withinThreshold;
        }

        DateTimeOffset? effectiveBefore = filter.DeletedBeforeUtc;
        if (filter.DeletedOlderThanDays is > 0)
        {
            var olderThreshold = nowUtc.AddDays(-filter.DeletedOlderThanDays.Value);
            effectiveBefore = effectiveBefore.HasValue && effectiveBefore.Value < olderThreshold
                ? effectiveBefore
                : olderThreshold;
        }

        var searchTarget = ParseSearchTarget(filter.SearchTarget);
        bool hasMinSize = filter.MinSizeBytes.HasValue;
        long minSize = filter.MinSizeBytes.GetValueOrDefault();
        bool hasMaxSize = filter.MaxSizeBytes.HasValue;
        long maxSize = filter.MaxSizeBytes.GetValueOrDefault();
        bool hasAfter = effectiveAfter.HasValue;
        var afterVal = effectiveAfter.GetValueOrDefault();
        bool hasBefore = effectiveBefore.HasValue;
        var beforeVal = effectiveBefore.GetValueOrDefault();
        bool hasSearch = searchRegex is not null || searchLiteral is not null;

        int initialCap = source is ICollection<RecycleItem> col ? Math.Min(col.Count, 256) : 0;
        var result = new List<RecycleItem>(initialCap);

        foreach (var item in source)
        {
            if (entryTypeMask != 0 && (entryTypeMask & (1 << (int)item.EntryType)) == 0)
                continue;

            if (healthMask != 0 && (healthMask & (1 << (int)item.HealthStatus)) == 0)
                continue;

            if (hasMinSize && item.SizeBytes < minSize)
                continue;

            if (hasMaxSize && item.SizeBytes > maxSize)
                continue;

            if (hasAfter && (!item.DeletedAtUtc.HasValue || item.DeletedAtUtc.Value < afterVal))
                continue;

            if (hasBefore && (!item.DeletedAtUtc.HasValue || item.DeletedAtUtc.Value > beforeVal))
                continue;

            if (iVersions is not null && (!item.IFileVersion.HasValue || !iVersions.Contains(item.IFileVersion.Value)))
                continue;

            if (volumes is not null && !volumes.Contains(item.VolumeRoot))
                continue;

            if (sids is not null && !sids.Contains(item.Sid))
                continue;

            if (fileSystems is not null && !fileSystems.Contains(item.FileSystem))
                continue;

            if (includeExts is not null)
            {
                var itemExtKey = string.IsNullOrEmpty(item.Extension) ? NoExtensionSentinel : item.Extension;
                if (item.EntryType == EntryType.Directory || !includeExts.Contains(itemExtKey))
                    continue;
            }

            if (excludeExts is not null && item.EntryType != EntryType.Directory)
            {
                var itemExtKey = string.IsNullOrEmpty(item.Extension) ? NoExtensionSentinel : item.Extension;
                if (excludeExts.Contains(itemExtKey))
                    continue;
            }

            if (hasSearch && !MatchesSearch(item, searchTarget, searchRegex, searchLiteral, comparison))
                continue;

            result.Add(item);
            totalSizeBytes += item.SizeBytes;
        }

        return result;
    }

    private static Regex GetOrCreateRegex(string pattern, bool caseSensitive)
    {
        var cacheKey = (pattern, caseSensitive);
        if (RegexCache.TryGetValue(cacheKey, out var cached))
            return cached;

        Regex compiled;
        try
        {
            var options = caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase;
            compiled = new Regex(pattern, options, RegexTimeout);
        }
        catch (ArgumentException ex)
        {
            throw new QueryValidationException("search", $"无效的正则表达式: {ex.Message}");
        }

        if (RegexCache.Count >= MaxCachedRegexes)
        {
            RegexCache.Clear();
        }
        RegexCache.TryAdd(cacheKey, compiled);
        return compiled;
    }

    private static int BuildEntryTypeMask(List<string>? values)
    {
        if (values is null || values.Count == 0) return 0;
        int mask = 0;
        foreach (var raw in values)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var trimmed = raw.AsSpan().Trim();
            mask |= 1 << 30; // Non-empty filter sentinel so unknown tokens match nothing
            if (trimmed.Equals("file", StringComparison.OrdinalIgnoreCase))
                mask |= 1 << (int)EntryType.File;
            else if (trimmed.Equals("directory", StringComparison.OrdinalIgnoreCase))
                mask |= 1 << (int)EntryType.Directory;
            else if (trimmed.Equals("unknown", StringComparison.OrdinalIgnoreCase))
                mask |= 1 << (int)EntryType.Unknown;
        }
        return mask;
    }

    private static int BuildHealthStatusMask(List<string>? values)
    {
        if (values is null || values.Count == 0) return 0;
        int mask = 0;
        foreach (var raw in values)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var trimmed = raw.AsSpan().Trim();
            mask |= 1 << 30;
            if (trimmed.Equals("normal", StringComparison.OrdinalIgnoreCase))
                mask |= 1 << (int)ItemHealthStatus.Normal;
            else if (trimmed.Equals("orphan_i", StringComparison.OrdinalIgnoreCase))
                mask |= 1 << (int)ItemHealthStatus.OrphanI;
            else if (trimmed.Equals("orphan_r", StringComparison.OrdinalIgnoreCase))
                mask |= 1 << (int)ItemHealthStatus.OrphanR;
            else if (trimmed.Equals("corrupted_i", StringComparison.OrdinalIgnoreCase))
                mask |= 1 << (int)ItemHealthStatus.CorruptedI;
        }
        return mask;
    }

    private static SearchTargetKind ParseSearchTarget(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return SearchTargetKind.All;
        if (raw.Equals("name", StringComparison.OrdinalIgnoreCase)) return SearchTargetKind.Name;
        if (raw.Equals("path", StringComparison.OrdinalIgnoreCase)) return SearchTargetKind.Path;
        if (raw.Equals("recycleKey", StringComparison.OrdinalIgnoreCase)) return SearchTargetKind.RecycleKey;
        return SearchTargetKind.All;
    }

    private static bool MatchesSearch(
        RecycleItem item,
        SearchTargetKind searchTarget,
        Regex? regex,
        string? literal,
        StringComparison comparison)
    {
        return searchTarget switch
        {
            SearchTargetKind.Name => MatchText(item.OriginalName, regex, literal, comparison),
            SearchTargetKind.Path => MatchText(item.OriginalPath, regex, literal, comparison),
            SearchTargetKind.RecycleKey =>
                MatchText(item.RecycleKey, regex, literal, comparison)
                || MatchText(item.IFilePath, regex, literal, comparison)
                || MatchText(item.RFilePath, regex, literal, comparison),
            _ => MatchText(item.OriginalName, regex, literal, comparison)
                || MatchText(item.OriginalPath, regex, literal, comparison)
                || MatchText(item.RecycleKey, regex, literal, comparison)
                || MatchText(item.AccountName, regex, literal, comparison)
                || MatchText(item.Sid, regex, literal, comparison)
        };
    }

    private static bool MatchText(string? value, Regex? regex, string? literal, StringComparison comparison)
    {
        if (string.IsNullOrEmpty(value)) return false;
        if (regex is not null)
        {
            try
            {
                return regex.IsMatch(value);
            }
            catch (RegexMatchTimeoutException)
            {
                return false;
            }
        }
        return value.Contains(literal!, comparison);
    }

    private static void SortInPlace(List<RecycleItem> items, List<SortCriterion>? criteria)
    {
        if (items.Count <= 1) return;

        ParsedSortCriterion[] parsed;
        if (criteria is { Count: > 0 })
        {
            parsed = new ParsedSortCriterion[criteria.Count];
            for (int i = 0; i < criteria.Count; i++)
            {
                var c = criteria[i];
                bool desc = string.Equals(c.Direction, "desc", StringComparison.OrdinalIgnoreCase);
                parsed[i] = new ParsedSortCriterion(ParseSortField(c.Field), desc);
            }
        }
        else
        {
            parsed = [new ParsedSortCriterion(SortField.DeletedAt, true)];
        }

        items.Sort(new RecycleItemComparer(parsed));
    }

    private static SortField ParseSortField(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return SortField.DeletedAt;
        return raw.ToLowerInvariant() switch
        {
            "originalname" or "name" => SortField.OriginalName,
            "originalpath" or "path" => SortField.OriginalPath,
            "volume" or "volumeroot" => SortField.Volume,
            "user" or "sid" => SortField.User,
            "size" or "sizebytes" => SortField.Size,
            "deletedat" or "deletedatutc" => SortField.DeletedAt,
            "extension" or "ext" => SortField.Extension,
            "entrytype" or "type" => SortField.EntryType,
            "healthstatus" or "status" => SortField.HealthStatus,
            "recyclekey" or "key" => SortField.RecycleKey,
            "iversion" or "ifileversion" => SortField.IVersion,
            _ => SortField.DeletedAt
        };
    }

    private static HashSet<string>? ToNormalizedSet(List<string>? values, Func<string, string> normalizer)
    {
        if (values is null || values.Count == 0)
            return null;

        var set = new HashSet<string>(values.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var v in values)
        {
            if (!string.IsNullOrWhiteSpace(v))
                set.Add(normalizer(v));
        }

        return set.Count == 0 ? null : set;
    }

    private static string NormalizeExtensionFilter(string raw)
    {
        var trimmed = raw.Trim();
        if (string.Equals(trimmed, NoExtensionSentinel, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "(none)", StringComparison.OrdinalIgnoreCase))
        {
            return NoExtensionSentinel;
        }

        return trimmed.StartsWith('.') ? trimmed.ToLowerInvariant() : "." + trimmed.ToLowerInvariant();
    }

    public static string HealthStatusToString(ItemHealthStatus status) => status switch
    {
        ItemHealthStatus.Normal => "normal",
        ItemHealthStatus.OrphanI => "orphan_i",
        ItemHealthStatus.OrphanR => "orphan_r",
        ItemHealthStatus.CorruptedI => "corrupted_i",
        _ => "unknown"
    };

    public static string EntryTypeToString(EntryType type) => type switch
    {
        EntryType.File => "file",
        EntryType.Directory => "directory",
        _ => "unknown"
    };
}
