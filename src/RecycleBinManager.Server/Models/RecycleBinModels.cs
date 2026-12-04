using System.Text.Json.Serialization;

namespace RecycleBinManager.Server.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ItemHealthStatus
{
    [JsonStringEnumMemberName("normal")]
    Normal,

    [JsonStringEnumMemberName("orphan_i")]
    OrphanI,

    [JsonStringEnumMemberName("orphan_r")]
    OrphanR,

    [JsonStringEnumMemberName("corrupted_i")]
    CorruptedI
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum EntryType
{
    [JsonStringEnumMemberName("file")]
    File,

    [JsonStringEnumMemberName("directory")]
    Directory,

    [JsonStringEnumMemberName("unknown")]
    Unknown
}

public sealed record VolumeInfo
{
    public required string RootPath { get; init; }
    public string VolumeLabel { get; init; } = "";
    public string DriveType { get; init; } = "";
    public string FileSystem { get; init; } = "";
    public long TotalSizeBytes { get; init; }
    public long AvailableFreeSpaceBytes { get; init; }
    public bool IsReady { get; init; }
    public bool RecycleBinExists { get; init; }
    public bool RecycleBinAccessible { get; init; }
    public string? AccessError { get; init; }
    public string RecycleBinPath { get; init; } = "";
    public int ItemCount { get; set; }
    public long TotalRecycleSizeBytes { get; set; }
    public int UserBinCount { get; set; }
    public DateTimeOffset? LastScannedAtUtc { get; init; }
}

public sealed record UserBinInfo
{
    public required string VolumeRoot { get; init; }
    public required string Sid { get; init; }
    public string? AccountName { get; init; }
    public bool IsResolved { get; init; }
    public bool IsAccessible { get; init; }
    public string? AccessError { get; init; }
    public required string BinPath { get; init; }
    public int ItemCount { get; set; }
    public long TotalSizeBytes { get; set; }
}

public sealed record NativeIFileMetadata
{
    public int? Version { get; init; }
    public long RawHeader { get; init; }
    public long OriginalSizeBytes { get; init; }
    public long RawDeletionFileTime { get; init; }
    public DateTimeOffset? DeletedAtUtc { get; init; }
    public string? OriginalPath { get; init; }
    public int FileByteLength { get; init; }
    public bool IsValid { get; init; }
    public string? ParseError { get; init; }
}

public sealed record RecycleItem
{
    public required string Id { get; init; }
    public required string VolumeRoot { get; init; }
    public required string FileSystem { get; init; }
    public required string Sid { get; init; }
    public string? AccountName { get; init; }
    public bool IsSidResolved { get; init; }
    public required string RecycleKey { get; init; }
    public ItemHealthStatus HealthStatus { get; init; }
    public EntryType EntryType { get; init; }
    public int? IFileVersion { get; init; }

    public string OriginalName { get; init; } = "";
    public string OriginalPath { get; init; } = "";
    public string OriginalDirectory { get; init; } = "";
    public string Extension { get; init; } = "";

    public long SizeBytes { get; init; }
    public long? ActualDiskSizeBytes { get; set; }
    public int? ChildItemCount { get; set; }
    public DateTimeOffset? DeletedAtUtc { get; init; }

    public bool HasIFile { get; init; }
    public string? IFilePath { get; init; }
    public bool HasRFile { get; init; }
    public string? RFilePath { get; init; }
    public bool IsReparsePoint { get; init; }
    public DateTimeOffset? RFileLastWriteUtc { get; init; }

    public NativeIFileMetadata? NativeMetadata { get; init; }
}

public sealed record ScanSnapshot
{
    public required DateTimeOffset ScannedAtUtc { get; init; }
    public long ScanDurationMs { get; init; }
    public bool IsAdministrator { get; init; }
    public string CurrentUser { get; init; } = "";
    public required IReadOnlyList<VolumeInfo> Volumes { get; init; }
    public required IReadOnlyList<UserBinInfo> UserBins { get; init; }
    public required IReadOnlyList<RecycleItem> Items { get; init; }
    public required IReadOnlyDictionary<string, RecycleItem> ItemsById { get; init; }
}
