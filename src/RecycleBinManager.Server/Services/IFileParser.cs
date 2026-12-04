using System.Buffers.Binary;
using System.Text;
using RecycleBinManager.Server.Models;

namespace RecycleBinManager.Server.Services;

public static class IFileParser
{
    private const int HeaderAndFixedMetadataBytes = 24; // 8 header + 8 size + 8 filetime
    private const int V1FixedPathBytes = 520;           // 260 UTF-16LE chars
    private const int V1MinimumBytes = HeaderAndFixedMetadataBytes + V1FixedPathBytes; // 544 bytes
    private const int V2HeaderBytes = 28;               // 24 + 4-byte path length
    private const int MaxReasonablePathChars = 32768;

    public static NativeIFileMetadata ParseFile(string filePath)
    {
        try
        {
            var bytes = File.ReadAllBytes(PathSafety.ToLongPath(filePath));
            return ParseBytes(bytes);
        }
        catch (Exception ex)
        {
            return new NativeIFileMetadata
            {
                IsValid = false,
                ParseError = $"读取 $I 文件失败: {ex.Message}"
            };
        }
    }

    public static NativeIFileMetadata ParseBytes(ReadOnlySpan<byte> data)
    {
        if (data.Length < HeaderAndFixedMetadataBytes)
        {
            return new NativeIFileMetadata
            {
                FileByteLength = data.Length,
                IsValid = false,
                ParseError = $"$I 文件长度不足（{data.Length} 字节，最少需要 {HeaderAndFixedMetadataBytes} 字节）。"
            };
        }

        long rawHeader = BinaryPrimitives.ReadInt64LittleEndian(data[0..8]);
        long originalSize = BinaryPrimitives.ReadInt64LittleEndian(data[8..16]);
        long rawFileTime = BinaryPrimitives.ReadInt64LittleEndian(data[16..24]);

        DateTimeOffset? deletedAtUtc = null;
        string? timeError = null;
        if (rawFileTime > 0)
        {
            try
            {
                deletedAtUtc = DateTimeOffset.FromFileTime(rawFileTime).ToUniversalTime();
            }
            catch (ArgumentOutOfRangeException)
            {
                timeError = $"无效的 FILETIME 值: {rawFileTime}";
            }
        }
        else if (rawFileTime < 0)
        {
            timeError = $"无效的负 FILETIME 值: {rawFileTime}";
        }

        if (originalSize < 0)
        {
            return new NativeIFileMetadata
            {
                Version = rawHeader is 1 or 2 ? (int)rawHeader : null,
                RawHeader = rawHeader,
                OriginalSizeBytes = originalSize,
                RawDeletionFileTime = rawFileTime,
                DeletedAtUtc = deletedAtUtc,
                FileByteLength = data.Length,
                IsValid = false,
                ParseError = $"无效的原始文件大小: {originalSize}"
            };
        }

        if (rawHeader == 1)
        {
            if (data.Length < V1MinimumBytes)
            {
                return new NativeIFileMetadata
                {
                    Version = 1,
                    RawHeader = rawHeader,
                    OriginalSizeBytes = originalSize,
                    RawDeletionFileTime = rawFileTime,
                    DeletedAtUtc = deletedAtUtc,
                    FileByteLength = data.Length,
                    IsValid = false,
                    ParseError = $"Version 1 $I 文件长度不足（{data.Length} 字节，期望至少 {V1MinimumBytes} 字节）。"
                };
            }

            var pathSpan = data.Slice(HeaderAndFixedMetadataBytes, V1FixedPathBytes);
            var originalPath = DecodeNullTerminatedUtf16Le(pathSpan);

            if (string.IsNullOrWhiteSpace(originalPath) || timeError is not null)
            {
                return new NativeIFileMetadata
                {
                    Version = 1,
                    RawHeader = rawHeader,
                    OriginalSizeBytes = originalSize,
                    RawDeletionFileTime = rawFileTime,
                    DeletedAtUtc = deletedAtUtc,
                    OriginalPath = originalPath,
                    FileByteLength = data.Length,
                    IsValid = false,
                    ParseError = timeError ?? "Version 1 $I 解析出的原始路径为空。"
                };
            }

            return new NativeIFileMetadata
            {
                Version = 1,
                RawHeader = rawHeader,
                OriginalSizeBytes = originalSize,
                RawDeletionFileTime = rawFileTime,
                DeletedAtUtc = deletedAtUtc,
                OriginalPath = originalPath,
                FileByteLength = data.Length,
                IsValid = true
            };
        }

        if (rawHeader == 2)
        {
            if (data.Length < V2HeaderBytes)
            {
                return new NativeIFileMetadata
                {
                    Version = 2,
                    RawHeader = rawHeader,
                    OriginalSizeBytes = originalSize,
                    RawDeletionFileTime = rawFileTime,
                    DeletedAtUtc = deletedAtUtc,
                    FileByteLength = data.Length,
                    IsValid = false,
                    ParseError = $"Version 2 $I 文件长度不足（{data.Length} 字节，至少需要 {V2HeaderBytes} 字节）。"
                };
            }

            uint charCount = BinaryPrimitives.ReadUInt32LittleEndian(data[24..28]);
            if (charCount == 0 || charCount > MaxReasonablePathChars)
            {
                return new NativeIFileMetadata
                {
                    Version = 2,
                    RawHeader = rawHeader,
                    OriginalSizeBytes = originalSize,
                    RawDeletionFileTime = rawFileTime,
                    DeletedAtUtc = deletedAtUtc,
                    FileByteLength = data.Length,
                    IsValid = false,
                    ParseError = $"Version 2 $I 路径字符数异常: {charCount}"
                };
            }

            long requiredBytes = V2HeaderBytes + (long)charCount * 2L;
            if (data.Length < requiredBytes)
            {
                return new NativeIFileMetadata
                {
                    Version = 2,
                    RawHeader = rawHeader,
                    OriginalSizeBytes = originalSize,
                    RawDeletionFileTime = rawFileTime,
                    DeletedAtUtc = deletedAtUtc,
                    FileByteLength = data.Length,
                    IsValid = false,
                    ParseError = $"Version 2 $I 文件被截断（实际 {data.Length} 字节，声明路径需要 {requiredBytes} 字节）。"
                };
            }

            var pathSpan = data.Slice(V2HeaderBytes, (int)(charCount * 2));
            var originalPath = DecodeNullTerminatedUtf16Le(pathSpan);

            if (string.IsNullOrWhiteSpace(originalPath) || timeError is not null)
            {
                return new NativeIFileMetadata
                {
                    Version = 2,
                    RawHeader = rawHeader,
                    OriginalSizeBytes = originalSize,
                    RawDeletionFileTime = rawFileTime,
                    DeletedAtUtc = deletedAtUtc,
                    OriginalPath = originalPath,
                    FileByteLength = data.Length,
                    IsValid = false,
                    ParseError = timeError ?? "Version 2 $I 解析出的原始路径为空。"
                };
            }

            return new NativeIFileMetadata
            {
                Version = 2,
                RawHeader = rawHeader,
                OriginalSizeBytes = originalSize,
                RawDeletionFileTime = rawFileTime,
                DeletedAtUtc = deletedAtUtc,
                OriginalPath = originalPath,
                FileByteLength = data.Length,
                IsValid = true
            };
        }

        return new NativeIFileMetadata
        {
            RawHeader = rawHeader,
            OriginalSizeBytes = originalSize,
            RawDeletionFileTime = rawFileTime,
            DeletedAtUtc = deletedAtUtc,
            FileByteLength = data.Length,
            IsValid = false,
            ParseError = $"不支持的 $I 版本头: {rawHeader}（仅支持 1 或 2）。"
        };
    }

    private static string DecodeNullTerminatedUtf16Le(ReadOnlySpan<byte> bytes)
    {
        int evenLen = bytes.Length - (bytes.Length % 2);
        var raw = Encoding.Unicode.GetString(bytes[..evenLen]);
        int nullIdx = raw.IndexOf('\0');
        return nullIdx >= 0 ? raw[..nullIdx] : raw;
    }
}
