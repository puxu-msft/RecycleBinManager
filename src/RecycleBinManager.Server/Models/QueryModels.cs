namespace RecycleBinManager.Server.Models;

public sealed record SortCriterion
{
    public string Field { get; init; } = "deletedAt";
    public string Direction { get; init; } = "desc";
}

public sealed record ItemFilter
{
    public List<string>? Volumes { get; init; }
    public List<string>? Sids { get; init; }
    public List<string>? FileSystems { get; init; }
    public List<string>? EntryTypes { get; init; }
    public List<string>? HealthStatuses { get; init; }
    public List<int>? IVersions { get; init; }
    public List<string>? IncludeExtensions { get; init; }
    public List<string>? ExcludeExtensions { get; init; }
    public string? Search { get; init; }
    public string SearchTarget { get; init; } = "all"; // all | name | path | recycleKey
    public bool UseRegex { get; init; }
    public bool CaseSensitive { get; init; }
    public long? MinSizeBytes { get; init; }
    public long? MaxSizeBytes { get; init; }
    public DateTimeOffset? DeletedAfterUtc { get; init; }
    public DateTimeOffset? DeletedBeforeUtc { get; init; }
    public int? DeletedWithinDays { get; init; }
    public int? DeletedOlderThanDays { get; init; }
}

public sealed record ItemQueryRequest
{
    public ItemFilter? Filter { get; init; }
    public List<SortCriterion>? Sort { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 100;
}

public sealed record ItemQueryResponse
{
    public required IReadOnlyList<RecycleItem> Items { get; init; }
    public int TotalCount { get; init; }
    public long TotalSizeBytes { get; init; }
    public int Page { get; init; }
    public int PageSize { get; init; }
    public int TotalPages { get; init; }
    public DateTimeOffset ScannedAtUtc { get; init; }
}

public sealed record SelectIdsResponse
{
    public required IReadOnlyList<string> Ids { get; init; }
    public int TotalCount { get; init; }
    public long TotalSizeBytes { get; init; }
}

public sealed record StatBucket
{
    public required string Key { get; init; }
    public required string Label { get; init; }
    public string? SubLabel { get; init; }
    public int Count { get; init; }
    public long SizeBytes { get; init; }
}

public sealed record StatsResponse
{
    public int TotalItems { get; init; }
    public long TotalSizeBytes { get; init; }
    public int FileCount { get; init; }
    public int DirectoryCount { get; init; }
    public int NormalCount { get; init; }
    public int OrphanICount { get; init; }
    public int OrphanRCount { get; init; }
    public int CorruptedICount { get; init; }
    public required IReadOnlyList<StatBucket> ByVolume { get; init; }
    public required IReadOnlyList<StatBucket> ByUser { get; init; }
    public required IReadOnlyList<StatBucket> TopExtensions { get; init; }
    public required IReadOnlyList<StatBucket> ByAge { get; init; }
    public required IReadOnlyList<StatBucket> ByHealth { get; init; }
}

public sealed record PresetDefinition
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public bool IsBuiltIn { get; init; }
    public required ItemFilter Filter { get; init; }
    public required List<SortCriterion> Sort { get; init; }
    public DateTimeOffset CreatedAtUtc { get; init; }
    public DateTimeOffset UpdatedAtUtc { get; init; }
}

public sealed record SavePresetRequest
{
    public required string Name { get; init; }
    public string? Description { get; init; }
    public required ItemFilter Filter { get; init; }
    public required List<SortCriterion> Sort { get; init; }
}

public sealed record ExportRequest
{
    public ItemFilter? Filter { get; init; }
    public List<SortCriterion>? Sort { get; init; }
    public string Format { get; init; } = "csv"; // csv | json
}
