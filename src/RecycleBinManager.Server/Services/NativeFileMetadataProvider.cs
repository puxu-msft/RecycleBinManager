using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using RecycleBinManager.Server.Models;

namespace RecycleBinManager.Server.Services;

public sealed record NativeEntryMetadata
{
    public bool Exists { get; init; }
    public bool IsDirectory { get; init; }
    public bool IsReparsePoint { get; init; }
    public long SizeBytes { get; init; }
    public DateTimeOffset? CreatedAtUtc { get; init; }
    public DateTimeOffset? LastWriteAtUtc { get; init; }
    public DateTimeOffset? LastAccessAtUtc { get; init; }
    public FileAttributes? Attributes { get; init; }
    public uint? HardLinkCount { get; init; }
    public NativeFileIdentity? NativeIdentity { get; init; }
    public string? Error { get; init; }
}

public interface INativeFileMetadataProvider
{
    /// <summary>
    /// Collects strictly metadata-only file/directory information without reading any file content.
    /// Never follows reparse points. Gracefully degrades on permission or API failures.
    /// </summary>
    NativeEntryMetadata CollectMetadata(string path);
}

public sealed class WindowsNativeFileMetadataProvider : INativeFileMetadataProvider
{
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint FileShareDelete = 0x00000004;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const int FileIdInfoClass = 0x12;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint LowDateTime;
        public uint HighDateTime;

        public DateTimeOffset? ToDateTimeOffsetUtc()
        {
            long raw = ((long)HighDateTime << 32) | LowDateTime;
            if (raw <= 0) return null;
            try
            {
                return DateTimeOffset.FromFileTime(raw).ToUniversalTime();
            }
            catch
            {
                return null;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public FileTime CreationTime;
        public FileTime LastAccessTime;
        public FileTime LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileId128
    {
        public ulong LowPart;
        public ulong HighPart;

        public string ToHexString()
        {
            Span<byte> bytes = stackalloc byte[16];
            BitConverter.TryWriteBytes(bytes[..8], LowPart);
            BitConverter.TryWriteBytes(bytes[8..], HighPart);
            return Convert.ToHexString(bytes);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo
    {
        public ulong VolumeSerialNumber;
        public FileId128 FileId;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle hFile,
        out ByHandleFileInformation lpFileInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(
        SafeFileHandle hFile,
        int fileInformationClass,
        out FileIdInfo lpFileInformation,
        uint dwBufferSize);

    public NativeEntryMetadata CollectMetadata(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return new NativeEntryMetadata { Exists = false };

        var longPath = PathSafety.ToLongPath(path);

        // Open handle with dwDesiredAccess = 0 (strictly metadata query: zero data read permission)
        // and FILE_FLAG_OPEN_REPARSE_POINT so symlinks/junctions are never traversed.
        using var handle = CreateFileW(
            longPath,
            dwDesiredAccess: 0,
            dwShareMode: FileShareRead | FileShareWrite | FileShareDelete,
            lpSecurityAttributes: IntPtr.Zero,
            dwCreationDisposition: OpenExisting,
            dwFlagsAndAttributes: FileFlagBackupSemantics | FileFlagOpenReparsePoint,
            hTemplateFile: IntPtr.Zero);

        if (!handle.IsInvalid)
        {
            return ReadMetadataFromHandle(handle, longPath);
        }

        int win32Err = Marshal.GetLastWin32Error();
        // ERROR_FILE_NOT_FOUND (2) or ERROR_PATH_NOT_FOUND (3)
        if (win32Err is 2 or 3)
        {
            return new NativeEntryMetadata { Exists = false };
        }

        return FallbackCollectViaBcl(longPath, $"Win32 CreateFileW(metadata) error {win32Err}");
    }

    private static NativeEntryMetadata ReadMetadataFromHandle(SafeFileHandle handle, string longPath)
    {
        NativeFileIdentity? identity = null;

        // Primary O(1) identity: 128-bit NTFS/ReFS FileId + 64-bit VolumeSerialNumber
        if (GetFileInformationByHandleEx(handle, FileIdInfoClass, out var idInfo, (uint)Marshal.SizeOf<FileIdInfo>()))
        {
            identity = new NativeFileIdentity
            {
                Kind = "file_id_128",
                VolumeSerialNumber = idInfo.VolumeSerialNumber.ToString("X16"),
                FileId = idInfo.FileId.ToHexString()
            };
        }

        if (GetFileInformationByHandle(handle, out var info))
        {
            var attrs = (FileAttributes)info.FileAttributes;
            bool isDir = attrs.HasFlag(FileAttributes.Directory);
            bool isReparse = attrs.HasFlag(FileAttributes.ReparsePoint);
            long size = isDir ? 0 : (((long)info.FileSizeHigh << 32) | info.FileSizeLow);

            if (identity is null)
            {
                ulong fileIndex = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
                identity = new NativeFileIdentity
                {
                    Kind = "file_index_64",
                    VolumeSerialNumber = info.VolumeSerialNumber.ToString("X8"),
                    FileId = fileIndex.ToString("X16")
                };
            }

            return new NativeEntryMetadata
            {
                Exists = true,
                IsDirectory = isDir,
                IsReparsePoint = isReparse,
                SizeBytes = size,
                CreatedAtUtc = info.CreationTime.ToDateTimeOffsetUtc(),
                LastWriteAtUtc = info.LastWriteTime.ToDateTimeOffsetUtc(),
                LastAccessAtUtc = info.LastAccessTime.ToDateTimeOffsetUtc(),
                Attributes = attrs,
                HardLinkCount = info.NumberOfLinks,
                NativeIdentity = identity
            };
        }

        // Handle opened but GetFileInformationByHandle failed; gracefully degrade to BCL metadata
        var bcl = FallbackCollectViaBcl(longPath, null);
        return bcl with { NativeIdentity = identity ?? bcl.NativeIdentity };
    }

    private static NativeEntryMetadata FallbackCollectViaBcl(string longPath, string? handleError)
    {
        if (!PathSafety.TryGetAttributes(longPath, out var attrs))
        {
            return new NativeEntryMetadata
            {
                Exists = false,
                Error = handleError
            };
        }

        bool isDir = attrs.HasFlag(FileAttributes.Directory);
        bool isReparse = attrs.HasFlag(FileAttributes.ReparsePoint);
        long size = 0;
        DateTimeOffset? created = null;
        DateTimeOffset? modified = null;
        DateTimeOffset? accessed = null;

        try
        {
            if (isDir)
            {
                var di = new DirectoryInfo(longPath);
                created = SafeUtc(di.CreationTimeUtc);
                modified = SafeUtc(di.LastWriteTimeUtc);
                accessed = SafeUtc(di.LastAccessTimeUtc);
            }
            else
            {
                var fi = new FileInfo(longPath);
                size = fi.Length;
                created = SafeUtc(fi.CreationTimeUtc);
                modified = SafeUtc(fi.LastWriteTimeUtc);
                accessed = SafeUtc(fi.LastAccessTimeUtc);
            }
        }
        catch (Exception ex)
        {
            handleError ??= ex.Message;
        }

        return new NativeEntryMetadata
        {
            Exists = true,
            IsDirectory = isDir,
            IsReparsePoint = isReparse,
            SizeBytes = size,
            CreatedAtUtc = created,
            LastWriteAtUtc = modified,
            LastAccessAtUtc = accessed,
            Attributes = attrs,
            NativeIdentity = null,
            Error = handleError
        };
    }

    private static DateTimeOffset? SafeUtc(DateTime dt)
    {
        if (dt.Year <= 1601) return null;
        return new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc));
    }
}
