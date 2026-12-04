using System.Globalization;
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
    public const string NoExtensionSentinel = "(无扩展名)";

    public static List<RecycleItem> FilterAndSort(
        IEnumerable<RecycleItem> source,
        ItemFilter? filter,
        List<SortCriterion>? sort,
        DateTimeOffset? nowUtc = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var filtered = ApplyFilter(source, filter, now);
        var sorted = ApplySort(filtered, sort);
        return sorted.ToList();
    }

    public static ItemQueryResponse Query(
        ScanSnapshot snapshot,
        ItemQueryRequest request,
        DateTimeOffset? nowUtc = null)
    {
        var matched = FilterAndSort(snapshot.Items, request.Filter, request.Sort, nowUtc);
        var totalCount = matched.Count;
        var totalSize = matched.Sum(i => i.SizeBytes);

        var pageSize = Math.Clamp(request.PageSize <= 0 ? 100 : request.PageSize, 1, 2000);
        var totalPages = Math.Max(1, (int)Math.Ceiling(totalCount / (double)pageSize));
        var page = Math.Clamp(request.Page <= 0 ? 1 : request.Page, 1, totalPages);

        var pageItems = matched
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToList();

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
        var matched = FilterAndSort(snapshot.Items, filter, sort, nowUtc);
        return new SelectIdsResponse
        {
            Ids = matched.Select(i => i.Id).ToList(),
            TotalCount = matched.Count,
            TotalSizeBytes = matched.Sum(i => i.SizeBytes)
        };
    }

    public static StatsResponse ComputeStats(
        IEnumerable<RecycleItem> items,
        int topExtensionsLimit = 12,
        DateTimeOffset? nowUtc = null)
    {
        var list = items as IList<RecycleItem> ?? items.ToList();
        var now = nowUtc ?? DateTimeOffset.UtcNow;

        var byVolume = list
            .GroupBy(i => i.VolumeRoot, StringComparer.OrdinalIgnoreCase)
            .Select(g => new StatBucket
            {
                Key = g.Key,
                Label = g.Key.TrimEnd('\\'),
                SubLabel = g.First().FileSystem,
                Count = g.Count(),
                SizeBytes = g.Sum(x => x.SizeBytes)
            })
            .OrderByDescending(b => b.SizeBytes)
            .ThenBy(b => b.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var byUser = list
            .GroupBy(i => i.Sid, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var first = g.First();
                return new StatBucket
                {
                    Key = first.Sid,
                    Label = first.AccountName ?? first.Sid,
                    SubLabel = first.IsSidResolved ? first.Sid : "孤立/未解析 SID",
                    Count = g.Count(),
                    SizeBytes = g.Sum(x => x.SizeBytes)
                };
            })
            .OrderByDescending(b => b.SizeBytes)
            .ThenByDescending(b => b.Count)
            .ToList();

        var topExtensions = list
            .Where(i => i.EntryType != EntryType.Directory)
            .GroupBy(i => string.IsNullOrEmpty(i.Extension) ? NoExtensionSentinel : i.Extension, StringComparer.OrdinalIgnoreCase)
            .Select(g => new StatBucket
            {
                Key = g.Key,
                Label = g.Key,
                Count = g.Count(),
                SizeBytes = g.Sum(x => x.SizeBytes)
            })
            .OrderByDescending(b => b.SizeBytes)
            .ThenByDescending(b => b.Count)
            .Take(topExtensionsLimit)
            .ToList();

        var ageBuckets = new (string Key, string Label, Func<RecycleItem, bool> Predicate)[]
        {
            ("1d", "24 小时内", i => i.DeletedAtUtc.HasValue && (now - i.DeletedAtUtc.Value).TotalDays <= 1),
            ("7d", "1 ~ 7 天", i => i.DeletedAtUtc.HasValue && (now - i.DeletedAtUtc.Value).TotalDays is > 1 and <= 7),
            ("30d", "7 ~ 30 天", i => i.DeletedAtUtc.HasValue && (now - i.DeletedAtUtc.Value).TotalDays is > 7 and <= 30),
            ("90d", "30 ~ 90 天", i => i.DeletedAtUtc.HasValue && (now - i.DeletedAtUtc.Value).TotalDays is > 30 and <= 90),
            ("90d+", "90 天以上", i => i.DeletedAtUtc.HasValue && (now - i.DeletedAtUtc.Value).TotalDays > 90),
            ("unknown", "未知时间", i => !i.DeletedAtUtc.HasValue)
        };

        var byAge = ageBuckets.Select(b =>
        {
            var matching = list.Where(b.Predicate).ToList();
            return new StatBucket
            {
                Key = b.Key,
                Label = b.Label,
                Count = matching.Count,
                SizeBytes = matching.Sum(x => x.SizeBytes)
            };
        }).ToList();

        var healthDefs = new (ItemHealthStatus Status, string Key, string Label)[]
        {
            (ItemHealthStatus.Normal, "normal", "正常配对 ($I + $R)"),
            (ItemHealthStatus.OrphanI, "orphan_i", "孤立 $I (缺少 $R)"),
            (ItemHealthStatus.OrphanR, "orphan_r", "孤立 $R (缺少 $I)"),
            (ItemHealthStatus.CorruptedI, "corrupted_i", "损坏 $I")
        };

        var byHealth = healthDefs.Select(h =>
        {
            var matching = list.Where(i => i.HealthStatus == h.Status).ToList();
            return new StatBucket
            {
                Key = h.Key,
                Label = h.Label,
                Count = matching.Count,
                SizeBytes = matching.Sum(x => x.SizeBytes)
            };
        }).ToList();

        return new StatsResponse
        {
            TotalItems = list.Count,
            TotalSizeBytes = list.Sum(i => i.SizeBytes),
            FileCount = list.Count(i => i.EntryType == EntryType.File),
            DirectoryCount = list.Count(i => i.EntryType == EntryType.Directory),
            NormalCount = list.Count(i => i.HealthStatus == ItemHealthStatus.Normal),
            OrphanICount = list.Count(i => i.HealthStatus == ItemHealthStatus.OrphanI),
            OrphanRCount = list.Count(i => i.HealthStatus == ItemHealthStatus.OrphanR),
            CorruptedICount = list.Count(i => i.HealthStatus == ItemHealthStatus.CorruptedI),
            ByVolume = byVolume,
            ByUser = byUser,
            TopExtensions = topExtensions,
            ByAge = byAge,
            ByHealth = byHealth
        };
    }

    public static byte[] ExportCsv(IReadOnlyList<RecycleItem> items)
    {
        var sb = new StringBuilder();
        sb.AppendLine("ID,卷,文件系统,用户,SID,原生状态,类型,$I版本,原始名称,原始路径,扩展名,大小(字节),删除时间(UTC),$I键,$I路径,$R路径,解析错误");

        foreach (var item in items)
        {
            sb.Append(CsvEscape(item.Id)).Append(',');
            sb.Append(CsvEscape(item.VolumeRoot)).Append(',');
            sb.Append(CsvEscape(item.FileSystem)).Append(',');
            sb.Append(CsvEscape(item.AccountName ?? "")).Append(',');
            sb.Append(CsvEscape(item.Sid)).Append(',');
            sb.Append(CsvEscape(HealthStatusToString(item.HealthStatus))).Append(',');
            sb.Append(CsvEscape(EntryTypeToString(item.EntryType))).Append(',');
            sb.Append(item.IFileVersion?.ToString(CultureInfo.InvariantCulture) ?? "").Append(',');
            sb.Append(CsvEscape(item.OriginalName)).Append(',');
            sb.Append(CsvEscape(item.OriginalPath)).Append(',');
            sb.Append(CsvEscape(item.Extension)).Append(',');
            sb.Append(item.SizeBytes.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(CsvEscape(item.DeletedAtUtc?.ToString("O", CultureInfo.InvariantCulture) ?? "")).Append(',');
            sb.Append(CsvEscape(item.RecycleKey)).Append(',');
            sb.Append(CsvEscape(item.IFilePath ?? "")).Append(',');
            sb.Append(CsvEscape(item.RFilePath ?? "")).Append(',');
            sb.AppendLine(CsvEscape(item.NativeMetadata?.ParseError ?? ""));
        }

        var bom = Encoding.UTF8.GetPreamble();
        var body = Encoding.UTF8.GetBytes(sb.ToString());
        var result = new byte[bom.Length + body.Length];
        Buffer.BlockCopy(bom, 0, result, 0, bom.Length);
        Buffer.BlockCopy(body, 0, result, bom.Length, body.Length);
        return result;
    }

    public static byte[] ExportJson(IReadOnlyList<RecycleItem> items)
    {
        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };
        return JsonSerializer.SerializeToUtf8Bytes(items, options);
    }

    private static IEnumerable<RecycleItem> ApplyFilter(
        IEnumerable<RecycleItem> source,
        ItemFilter? filter,
        DateTimeOffset nowUtc)
    {
        if (filter is null)
            return source;

        HashSet<string>? volumes = ToNormalizedSet(filter.Volumes, PathSafety.NormalizeRootPath);
        HashSet<string>? sids = ToNormalizedSet(filter.Sids, s => s.Trim());
        HashSet<string>? fileSystems = ToNormalizedSet(filter.FileSystems, s => s.Trim());
        HashSet<string>? entryTypes = ToNormalizedSet(filter.EntryTypes, s => s.Trim());
        HashSet<string>? healthStatuses = ToNormalizedSet(filter.HealthStatuses, s => s.Trim());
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
                try
                {
                    var options = filter.CaseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase;
                    searchRegex = new Regex(filter.Search, options, RegexTimeout);
                }
                catch (ArgumentException ex)
                {
                    throw new QueryValidationException("search", $"无效的正则表达式: {ex.Message}");
                }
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

        var searchTarget = (filter.SearchTarget ?? "all").ToLowerInvariant();

        return source.Where(item =>
        {
            if (volumes is not null && !volumes.Contains(item.VolumeRoot))
                return false;

            if (sids is not null && !sids.Contains(item.Sid))
                return false;

            if (fileSystems is not null && !fileSystems.Contains(item.FileSystem))
                return false;

            if (entryTypes is not null && !entryTypes.Contains(EntryTypeToString(item.EntryType)))
                return false;

            if (healthStatuses is not null && !healthStatuses.Contains(HealthStatusToString(item.HealthStatus)))
                return false;

            if (iVersions is not null)
            {
                if (!item.IFileVersion.HasValue || !iVersions.Contains(item.IFileVersion.Value))
                    return false;
            }

            if (includeExts is not null)
            {
                var itemExtKey = string.IsNullOrEmpty(item.Extension) ? NoExtensionSentinel : item.Extension;
                if (item.EntryType == EntryType.Directory || !includeExts.Contains(itemExtKey))
                    return false;
            }

            if (excludeExts is not null && item.EntryType != EntryType.Directory)
            {
                var itemExtKey = string.IsNullOrEmpty(item.Extension) ? NoExtensionSentinel : item.Extension;
                if (excludeExts.Contains(itemExtKey))
                    return false;
            }

            if (filter.MinSizeBytes.HasValue && item.SizeBytes < filter.MinSizeBytes.Value)
                return false;

            if (filter.MaxSizeBytes.HasValue && item.SizeBytes > filter.MaxSizeBytes.Value)
                return false;

            if (effectiveAfter.HasValue)
            {
                if (!item.DeletedAtUtc.HasValue || item.DeletedAtUtc.Value < effectiveAfter.Value)
                    return false;
            }

            if (effectiveBefore.HasValue)
            {
                if (!item.DeletedAtUtc.HasValue || item.DeletedAtUtc.Value > effectiveBefore.Value)
                    return false;
            }

            if (searchRegex is not null || searchLiteral is not null)
            {
                if (!MatchesSearch(item, searchTarget, searchRegex, searchLiteral, comparison))
                    return false;
            }

            return true;
        });
    }

    private static bool MatchesSearch(
        RecycleItem item,
        string searchTarget,
        Regex? regex,
        string? literal,
        StringComparison comparison)
    {
        bool MatchText(string? value)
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

        return searchTarget switch
        {
            "name" => MatchText(item.OriginalName),
            "path" => MatchText(item.OriginalPath),
            "recyclekey" => MatchText(item.RecycleKey) || MatchText(item.IFilePath) || MatchText(item.RFilePath),
            _ => MatchText(item.OriginalName)
                || MatchText(item.OriginalPath)
                || MatchText(item.RecycleKey)
                || MatchText(item.AccountName)
                || MatchText(item.Sid)
        };
    }

    private static IEnumerable<RecycleItem> ApplySort(
        IEnumerable<RecycleItem> source,
        List<SortCriterion>? criteria)
    {
        var effective = criteria is { Count: > 0 }
            ? criteria
            : [new SortCriterion { Field = "deletedAt", Direction = "desc" }];

        IOrderedEnumerable<RecycleItem>? ordered = null;

        foreach (var criterion in effective)
        {
            var desc = string.Equals(criterion.Direction, "desc", StringComparison.OrdinalIgnoreCase);
            var field = (criterion.Field ?? "deletedAt").ToLowerInvariant();

            ordered = ordered is null
                ? ApplyFirstSort(source, field, desc)
                : ApplyThenSort(ordered, field, desc);
        }

        return ordered?.ThenBy(i => i.Id, StringComparer.Ordinal) ?? source;
    }

    private static IOrderedEnumerable<RecycleItem> ApplyFirstSort(IEnumerable<RecycleItem> src, string field, bool desc)
    {
        return field switch
        {
            "originalname" or "name" => desc
                ? src.OrderByDescending(i => i.OriginalName, StringComparer.OrdinalIgnoreCase)
                : src.OrderBy(i => i.OriginalName, StringComparer.OrdinalIgnoreCase),
            "originalpath" or "path" => desc
                ? src.OrderByDescending(i => i.OriginalPath, StringComparer.OrdinalIgnoreCase)
                : src.OrderBy(i => i.OriginalPath, StringComparer.OrdinalIgnoreCase),
            "volume" or "volumeroot" => desc
                ? src.OrderByDescending(i => i.VolumeRoot, StringComparer.OrdinalIgnoreCase)
                : src.OrderBy(i => i.VolumeRoot, StringComparer.OrdinalIgnoreCase),
            "user" or "sid" => desc
                ? src.OrderByDescending(i => i.AccountName ?? i.Sid, StringComparer.OrdinalIgnoreCase)
                : src.OrderBy(i => i.AccountName ?? i.Sid, StringComparer.OrdinalIgnoreCase),
            "size" or "sizebytes" => desc
                ? src.OrderByDescending(i => i.SizeBytes)
                : src.OrderBy(i => i.SizeBytes),
            "deletedat" or "deletedatutc" => desc
                ? src.OrderByDescending(i => i.DeletedAtUtc ?? DateTimeOffset.MinValue)
                : src.OrderBy(i => i.DeletedAtUtc ?? DateTimeOffset.MaxValue),
            "extension" or "ext" => desc
                ? src.OrderByDescending(i => i.Extension, StringComparer.OrdinalIgnoreCase)
                : src.OrderBy(i => i.Extension, StringComparer.OrdinalIgnoreCase),
            "entrytype" or "type" => desc
                ? src.OrderByDescending(i => (int)i.EntryType)
                : src.OrderBy(i => (int)i.EntryType),
            "healthstatus" or "status" => desc
                ? src.OrderByDescending(i => (int)i.HealthStatus)
                : src.OrderBy(i => (int)i.HealthStatus),
            "recyclekey" or "key" => desc
                ? src.OrderByDescending(i => i.RecycleKey, StringComparer.OrdinalIgnoreCase)
                : src.OrderBy(i => i.RecycleKey, StringComparer.OrdinalIgnoreCase),
            "iversion" or "ifileversion" => desc
                ? src.OrderByDescending(i => i.IFileVersion ?? 0)
                : src.OrderBy(i => i.IFileVersion ?? 0),
            _ => desc
                ? src.OrderByDescending(i => i.DeletedAtUtc ?? DateTimeOffset.MinValue)
                : src.OrderBy(i => i.DeletedAtUtc ?? DateTimeOffset.MaxValue)
        };
    }

    private static IOrderedEnumerable<RecycleItem> ApplyThenSort(IOrderedEnumerable<RecycleItem> src, string field, bool desc)
    {
        return field switch
        {
            "originalname" or "name" => desc
                ? src.ThenByDescending(i => i.OriginalName, StringComparer.OrdinalIgnoreCase)
                : src.ThenBy(i => i.OriginalName, StringComparer.OrdinalIgnoreCase),
            "originalpath" or "path" => desc
                ? src.ThenByDescending(i => i.OriginalPath, StringComparer.OrdinalIgnoreCase)
                : src.ThenBy(i => i.OriginalPath, StringComparer.OrdinalIgnoreCase),
            "volume" or "volumeroot" => desc
                ? src.ThenByDescending(i => i.VolumeRoot, StringComparer.OrdinalIgnoreCase)
                : src.ThenBy(i => i.VolumeRoot, StringComparer.OrdinalIgnoreCase),
            "user" or "sid" => desc
                ? src.ThenByDescending(i => i.AccountName ?? i.Sid, StringComparer.OrdinalIgnoreCase)
                : src.ThenBy(i => i.AccountName ?? i.Sid, StringComparer.OrdinalIgnoreCase),
            "size" or "sizebytes" => desc
                ? src.ThenByDescending(i => i.SizeBytes)
                : src.ThenBy(i => i.SizeBytes),
            "deletedat" or "deletedatutc" => desc
                ? src.ThenByDescending(i => i.DeletedAtUtc ?? DateTimeOffset.MinValue)
                : src.ThenBy(i => i.DeletedAtUtc ?? DateTimeOffset.MaxValue),
            "extension" or "ext" => desc
                ? src.ThenByDescending(i => i.Extension, StringComparer.OrdinalIgnoreCase)
                : src.ThenBy(i => i.Extension, StringComparer.OrdinalIgnoreCase),
            "entrytype" or "type" => desc
                ? src.ThenByDescending(i => (int)i.EntryType)
                : src.ThenBy(i => (int)i.EntryType),
            "healthstatus" or "status" => desc
                ? src.ThenByDescending(i => (int)i.HealthStatus)
                : src.ThenBy(i => (int)i.HealthStatus),
            "recyclekey" or "key" => desc
                ? src.ThenByDescending(i => i.RecycleKey, StringComparer.OrdinalIgnoreCase)
                : src.ThenBy(i => i.RecycleKey, StringComparer.OrdinalIgnoreCase),
            "iversion" or "ifileversion" => desc
                ? src.ThenByDescending(i => i.IFileVersion ?? 0)
                : src.ThenBy(i => i.IFileVersion ?? 0),
            _ => desc
                ? src.ThenByDescending(i => i.DeletedAtUtc ?? DateTimeOffset.MinValue)
                : src.ThenBy(i => i.DeletedAtUtc ?? DateTimeOffset.MaxValue)
        };
    }

    private static HashSet<string>? ToNormalizedSet(List<string>? values, Func<string, string> normalizer)
    {
        if (values is null || values.Count == 0)
            return null;

        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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

    private static string CsvEscape(string value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        if (value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r'))
        {
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }
        return value;
    }
}
