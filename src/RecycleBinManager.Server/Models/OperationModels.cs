using System.Text.Json.Serialization;

namespace RecycleBinManager.Server.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ConflictStrategy
{
    [JsonStringEnumMemberName("skip")]
    Skip,

    [JsonStringEnumMemberName("rename")]
    Rename,

    [JsonStringEnumMemberName("overwrite")]
    Overwrite
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ExtractMode
{
    [JsonStringEnumMemberName("preserve_structure")]
    PreserveStructure,

    [JsonStringEnumMemberName("flat")]
    Flat
}

public sealed record RestorePrecheckRequest
{
    public required List<string> ItemIds { get; init; }
}

public sealed record RestorePrecheckItem
{
    public required string ItemId { get; init; }
    public string OriginalName { get; init; } = "";
    public string OriginalPath { get; init; } = "";
    public string VolumeRoot { get; init; } = "";
    public long SizeBytes { get; init; }
    public bool CanRestore { get; init; }
    public bool TargetExists { get; init; }
    public bool ParentDirectoryMissing { get; init; }
    public string? Reason { get; init; }
}

public sealed record RestorePrecheckResponse
{
    public required IReadOnlyList<RestorePrecheckItem> Items { get; init; }
    public int RestorableCount { get; init; }
    public int ConflictCount { get; init; }
    public int MissingParentCount { get; init; }
    public int UnrestorableCount { get; init; }
}

public sealed record RestoreRequest
{
    public required List<string> ItemIds { get; init; }
    public ConflictStrategy ConflictStrategy { get; init; } = ConflictStrategy.Skip;
}

public sealed record ExtractRequest
{
    public required List<string> ItemIds { get; init; }
    public required string TargetDirectory { get; init; }
    public ExtractMode Mode { get; init; } = ExtractMode.PreserveStructure;
    public ConflictStrategy ConflictStrategy { get; init; } = ConflictStrategy.Rename;
    public bool DeleteAfterExtract { get; init; }
}

public sealed record DeleteRequest
{
    public required List<string> ItemIds { get; init; }
}

public sealed record DeleteSummaryRequest
{
    public required List<string> ItemIds { get; init; }
}

public sealed record DeleteSummaryResponse
{
    public int TotalCount { get; init; }
    public long TotalSizeBytes { get; init; }
    public int DirectoryCount { get; init; }
    public int OrphanCount { get; init; }
    public required IReadOnlyList<StatBucket> ByVolume { get; init; }
}

public sealed record BatchItemResult
{
    public required string ItemId { get; init; }
    public string OriginalName { get; init; } = "";
    public required string Status { get; init; } // succeeded | skipped | failed
    public string? OutputPath { get; init; }
    public string? Message { get; init; }
    public bool RequiresElevation { get; init; }
}

public sealed record BatchOperationResponse
{
    public string? AuditId { get; init; }
    public int TotalRequested { get; init; }
    public int SucceededCount { get; init; }
    public int SkippedCount { get; init; }
    public int FailedCount { get; init; }
    public bool RequiresElevation { get; init; }
    public required IReadOnlyList<BatchItemResult> Results { get; init; }
}

public sealed record SystemStatusResponse
{
    public required string InstanceId { get; init; }
    public bool IsAdministrator { get; init; }
    public string CurrentUser { get; init; } = "";
    public bool IsSupervised { get; init; }
    public bool CanElevateRestart { get; init; }
    public string LastElevationOutcome { get; init; } = "none"; // none | elevated | cancelled | failed
    public string? LastElevationMessage { get; init; }
    public bool HasAccessRestrictions { get; init; }
    public int RestrictedVolumeCount { get; init; }
    public int RestrictedUserBinCount { get; init; }
    public required IReadOnlyList<string> RestrictedDetails { get; init; }
}

public sealed record DirectoryEntryItem
{
    public required string Name { get; init; }
    public required string RelativePath { get; init; }
    public bool IsDirectory { get; init; }
    public bool IsReparsePoint { get; init; }
    public long SizeBytes { get; init; }
    public DateTimeOffset LastWriteUtc { get; init; }
    public string Extension { get; init; } = "";
}

public sealed record DirectoryBrowseResponse
{
    public required string ItemId { get; init; }
    public required string CurrentRelativePath { get; init; }
    public required IReadOnlyList<DirectoryEntryItem> Entries { get; init; }
    public int TotalEntries { get; init; }
    public int Page { get; init; }
    public int PageSize { get; init; }
    public bool HasMore { get; init; }
}

public sealed record FilePreviewResponse
{
    public required string ItemId { get; init; }
    public string RelativePath { get; init; } = "";
    public string FileName { get; init; } = "";
    public required string Kind { get; init; } // text | image | binary | unsupported | error
    public string? Content { get; init; }
    public string? ImageUrl { get; init; }
    public string? MimeType { get; init; }
    public long FileSizeBytes { get; init; }
    public bool Truncated { get; init; }
    public string? Message { get; init; }
    public bool RequiresElevation { get; init; }
}

public sealed record DiskUsageMeasureResponse
{
    public required string ItemId { get; init; }
    public long ActualDiskSizeBytes { get; init; }
    public int ChildItemCount { get; init; }
    public int ReparsePointSkippedCount { get; init; }
}
