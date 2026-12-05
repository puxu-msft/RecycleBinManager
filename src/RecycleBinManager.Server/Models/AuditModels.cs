using System.Text.Json.Serialization;

namespace RecycleBinManager.Server.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AuditOperationType
{
    [JsonStringEnumMemberName("delete")]
    Delete,

    [JsonStringEnumMemberName("restore")]
    Restore,

    [JsonStringEnumMemberName("extract")]
    Extract,

    [JsonStringEnumMemberName("elevate")]
    Elevate
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AuditRecordStatus
{
    [JsonStringEnumMemberName("succeeded")]
    Succeeded,

    [JsonStringEnumMemberName("partial")]
    Partial,

    [JsonStringEnumMemberName("failed")]
    Failed,

    [JsonStringEnumMemberName("skipped")]
    Skipped,

    [JsonStringEnumMemberName("accepted")]
    Accepted,

    [JsonStringEnumMemberName("rejected")]
    Rejected
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AuditNodeKind
{
    [JsonStringEnumMemberName("prefix")]
    Prefix,

    [JsonStringEnumMemberName("file")]
    File,

    [JsonStringEnumMemberName("directory")]
    Directory,

    [JsonStringEnumMemberName("reparse_point")]
    ReparsePoint,

    [JsonStringEnumMemberName("unknown")]
    Unknown
}

public static class AuditPolicies
{
    public const string MetadataOnlyNoContentRead = "metadata_only_no_content_read";
    public const int CurrentSchemaVersion = 1;
}

public sealed record NativeFileIdentity
{
    /// <summary>
    /// "file_id_128" (GetFileInformationByHandleEx FileIdInfo) or "file_index_64" (GetFileInformationByHandle fallback).
    /// </summary>
    public required string Kind { get; init; }
    public required string VolumeSerialNumber { get; init; }
    public required string FileId { get; init; }
}

public sealed record AuditRequestParameters
{
    public ConflictStrategy? ConflictStrategy { get; init; }
    public ExtractMode? ExtractMode { get; init; }
    public string? TargetDirectory { get; init; }
    public bool? DeleteAfterExtract { get; init; }
    public bool? IsSupervised { get; init; }
    public bool? Accepted { get; init; }
    public int? HttpStatusCode { get; init; }
    public string? Message { get; init; }
}

public sealed record AuditTreeNode
{
    public required string Name { get; init; }
    public AuditNodeKind NodeKind { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsVirtualPrefix { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsOperationTarget { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsReparsePoint { get; init; }

    public long SizeBytes { get; init; }
    public long? RecordedSizeBytes { get; init; }
    public int? DescendantFileCount { get; init; }
    public int? DescendantDirectoryCount { get; init; }
    public int? DescendantReparsePointCount { get; init; }

    public DateTimeOffset? CreatedAtUtc { get; init; }
    public DateTimeOffset? LastWriteAtUtc { get; init; }
    public DateTimeOffset? LastAccessAtUtc { get; init; }
    public DateTimeOffset? DeletedAtUtc { get; init; }

    public string? Attributes { get; init; }
    public string? Extension { get; init; }
    public uint? HardLinkCount { get; init; }
    public NativeFileIdentity? NativeIdentity { get; init; }

    // RecycleBin metadata (populated on operation targets)
    public string? ItemId { get; init; }
    public string? VolumeRoot { get; init; }
    public string? FileSystem { get; init; }
    public string? Sid { get; init; }
    public string? AccountName { get; init; }
    public bool? IsSidResolved { get; init; }
    public string? RecycleKey { get; init; }
    public int? IFileVersion { get; init; }
    public ItemHealthStatus? HealthStatus { get; init; }
    public bool? HasIFile { get; init; }
    public bool? HasRFile { get; init; }
    public string? IFilePath { get; init; }
    public string? RFilePath { get; init; }

    // Execution result (populated on operation targets)
    public string? ResultStatus { get; init; } // succeeded | skipped | failed
    public string? OutputPath { get; init; }
    public string? ResultMessage { get; init; }
    public bool? RequiresElevation { get; init; }

    public string? MetadataError { get; init; }

    public List<AuditTreeNode>? Children { get; init; }
}

public sealed record AuditRecordSummary
{
    public required string AuditId { get; init; }
    public int SchemaVersion { get; init; } = AuditPolicies.CurrentSchemaVersion;
    public string MetadataPolicy { get; init; } = AuditPolicies.MetadataOnlyNoContentRead;
    public AuditOperationType OperationType { get; init; }
    public AuditRecordStatus Status { get; init; }

    public DateTimeOffset StartedAtUtc { get; init; }
    public DateTimeOffset CompletedAtUtc { get; init; }
    public long DurationMs { get; init; }

    public string ActorUser { get; init; } = "";
    public bool IsAdministrator { get; init; }
    public string MachineName { get; init; } = "";
    public string? InstanceId { get; init; }
    public AuditRequestParameters? RequestParameters { get; init; }

    public int RequestedCount { get; init; }
    public int SucceededCount { get; init; }
    public int SkippedCount { get; init; }
    public int FailedCount { get; init; }
    public bool RequiresElevation { get; init; }

    public int TotalNodeCount { get; init; }
    public int TotalFileCount { get; init; }
    public int TotalDirectoryCount { get; init; }
    public int TotalReparsePointCount { get; init; }
    public long TotalSizeBytes { get; init; }

    public IReadOnlyList<string> Volumes { get; init; } = [];
    public IReadOnlyList<string> Sids { get; init; } = [];
    public IReadOnlyList<string> SamplePaths { get; init; } = [];

    public string? DetailFile { get; init; }
    public long UncompressedBytes { get; init; }
    public long CompressedBytes { get; init; }
}

public sealed record AuditRecordDetail
{
    public required AuditRecordSummary Summary { get; init; }
    public required IReadOnlyList<AuditTreeNode> Roots { get; init; }
}

public sealed record AuditRecordDetailResponse
{
    public required AuditRecordSummary Summary { get; init; }
    public required IReadOnlyList<AuditTreeNode> Roots { get; init; }
    public string? AppliedSearch { get; init; }
    public int? MatchedNodeCount { get; init; }
}

public sealed record AuditQueryRequest
{
    public List<AuditOperationType>? OperationTypes { get; init; }
    public List<AuditRecordStatus>? Statuses { get; init; }
    public string? Search { get; init; }
    public DateTimeOffset? FromUtc { get; init; }
    public DateTimeOffset? ToUtc { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 50;
}

public sealed record AuditQueryResponse
{
    public required IReadOnlyList<AuditRecordSummary> Items { get; init; }
    public int TotalCount { get; init; }
    public int Page { get; init; }
    public int PageSize { get; init; }
    public int TotalPages { get; init; }
    public string StorageDirectory { get; init; } = "";
    public int RecentRingBufferCount { get; init; }
    public int RecentRingBufferCapacity { get; init; }
}

public sealed record AuditFlattenedRow
{
    public required string AuditId { get; init; }
    public AuditOperationType OperationType { get; init; }
    public DateTimeOffset StartedAtUtc { get; init; }
    public string ActorUser { get; init; } = "";
    public bool IsAdministrator { get; init; }

    public AuditNodeKind NodeKind { get; init; }
    public bool IsOperationTarget { get; init; }
    public required string FullLogicalPath { get; init; }
    public required string Name { get; init; }

    public long SizeBytes { get; init; }
    public long? RecordedSizeBytes { get; init; }
    public int? DescendantFileCount { get; init; }
    public int? DescendantDirectoryCount { get; init; }
    public int? DescendantReparsePointCount { get; init; }

    public DateTimeOffset? CreatedAtUtc { get; init; }
    public DateTimeOffset? LastWriteAtUtc { get; init; }
    public DateTimeOffset? LastAccessAtUtc { get; init; }
    public DateTimeOffset? DeletedAtUtc { get; init; }

    public string? Attributes { get; init; }
    public bool IsReparsePoint { get; init; }
    public string? Extension { get; init; }
    public uint? HardLinkCount { get; init; }
    public NativeFileIdentity? NativeIdentity { get; init; }

    public string? ItemId { get; init; }
    public string? VolumeRoot { get; init; }
    public string? FileSystem { get; init; }
    public string? Sid { get; init; }
    public string? AccountName { get; init; }
    public string? RecycleKey { get; init; }
    public int? IFileVersion { get; init; }
    public ItemHealthStatus? HealthStatus { get; init; }

    public string? ResultStatus { get; init; }
    public string? OutputPath { get; init; }
    public string? ResultMessage { get; init; }
    public bool? RequiresElevation { get; init; }
    public string? MetadataError { get; init; }
}
