using System.ComponentModel;

namespace RecycleBinManager.Server.Services;

public static class PathSafety
{
    private const string ExtendedLengthPrefix = @"\\?\";
    private const string ExtendedUncPrefix = @"\\?\UNC\";

    public static string StripLongPathPrefix(string path)
    {
        if (string.IsNullOrEmpty(path)) return path;
        if (path.StartsWith(ExtendedUncPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return @"\\" + path[ExtendedUncPrefix.Length..];
        }
        if (path.StartsWith(ExtendedLengthPrefix, StringComparison.Ordinal))
        {
            return path[ExtendedLengthPrefix.Length..];
        }
        return path;
    }

    public static string ToLongPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return path;
        if (path.StartsWith(ExtendedLengthPrefix, StringComparison.Ordinal) ||
            path.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            return path;
        }

        var full = Path.GetFullPath(path);
        if (full.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return ExtendedUncPrefix + full[2..];
        }

        return ExtendedLengthPrefix + full;
    }

    public static string NormalizeRootPath(string rootPath)
    {
        var stripped = StripLongPathPrefix(rootPath).Trim();
        var full = Path.GetFullPath(stripped);
        return full.EndsWith(Path.DirectorySeparatorChar) ? full : full + Path.DirectorySeparatorChar;
    }

    public static bool IsStrictlyUnderDirectory(string candidatePath, string allowedRoot)
    {
        if (string.IsNullOrWhiteSpace(candidatePath) || string.IsNullOrWhiteSpace(allowedRoot))
            return false;

        if (candidatePath.Contains('\0') || allowedRoot.Contains('\0'))
            return false;

        try
        {
            var normCandidate = Path.GetFullPath(StripLongPathPrefix(candidatePath))
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var normRoot = Path.GetFullPath(StripLongPathPrefix(allowedRoot))
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            var rootPrefix = normRoot + Path.DirectorySeparatorChar;
            return normCandidate.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)
                && normCandidate.Length > rootPrefix.Length;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsInsideVolumeRecycleBin(string candidatePath, string volumeRoot)
    {
        var recycleBinRoot = Path.Combine(NormalizeRootPath(volumeRoot), "$Recycle.Bin");
        return IsStrictlyUnderDirectory(candidatePath, recycleBinRoot);
    }

    /// <summary>
    /// Safely resolves a relative path inside a $R directory, rejecting path traversal,
    /// rooted paths, alternate data streams, and walking across reparse points.
    /// </summary>
    public static string ResolveSafeSubPath(string rootDir, string? relativePath, bool allowRoot = true)
    {
        var cleanRoot = Path.GetFullPath(StripLongPathPrefix(rootDir))
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (string.IsNullOrWhiteSpace(relativePath))
        {
            if (!allowRoot)
                throw new RecycleBinSecurityException("路径不能为空。");
            return cleanRoot;
        }

        if (relativePath.Contains('\0') || relativePath.Contains(':'))
            throw new RecycleBinSecurityException("路径包含非法字符。");

        var normalizedRel = relativePath.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
        if (Path.IsPathRooted(relativePath) || Path.IsPathRooted(normalizedRel))
            throw new RecycleBinSecurityException("不允许使用绝对路径。");

        var segments = normalizedRel.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        var current = cleanRoot;

        foreach (var seg in segments)
        {
            if (seg == "." || seg == "..")
                throw new RecycleBinSecurityException("检测到路径穿越尝试。");

            // Check that the current directory itself is not a reparse point before descending
            var curLong = ToLongPath(current);
            if (TryGetAttributes(curLong, out var curAttr) && curAttr.HasFlag(FileAttributes.ReparsePoint))
            {
                throw new RecycleBinSecurityException("禁止穿透符号链接或重解析点目录。");
            }

            current = Path.Combine(current, seg);
            if (!IsStrictlyUnderDirectory(current, cleanRoot))
                throw new RecycleBinSecurityException("解析后的路径超出允许范围。");
        }

        return current;
    }

    public static bool TryGetAttributes(string longPath, out FileAttributes attributes)
    {
        try
        {
            attributes = File.GetAttributes(longPath);
            return true;
        }
        catch (FileNotFoundException)
        {
            attributes = default;
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            attributes = default;
            return false;
        }
        catch (IOException)
        {
            attributes = default;
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            attributes = default;
            return false;
        }
    }

    public static bool PathExists(string path)
    {
        return TryGetAttributes(ToLongPath(path), out _);
    }

    public static bool IsReparsePoint(string path)
    {
        return TryGetAttributes(ToLongPath(path), out var attr) && attr.HasFlag(FileAttributes.ReparsePoint);
    }

    /// <summary>
    /// Deletes a file or directory safely WITHOUT ever traversing into reparse points / symlinks / junctions.
    /// </summary>
    public static void SafeDelete(string path)
    {
        var longPath = ToLongPath(path);
        if (!TryGetAttributes(longPath, out var attr))
        {
            return;
        }

        if (attr.HasFlag(FileAttributes.ReparsePoint))
        {
            if (attr.HasFlag(FileAttributes.Directory))
            {
                Directory.Delete(longPath, recursive: false);
            }
            else
            {
                File.Delete(longPath);
            }
            return;
        }

        if (attr.HasFlag(FileAttributes.Directory))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(longPath))
            {
                SafeDelete(entry);
            }

            if (attr.HasFlag(FileAttributes.ReadOnly) || attr.HasFlag(FileAttributes.System) || attr.HasFlag(FileAttributes.Hidden))
            {
                try
                {
                    File.SetAttributes(longPath, FileAttributes.Directory);
                }
                catch
                {
                    // Best effort before delete
                }
            }

            Directory.Delete(longPath, recursive: false);
        }
        else
        {
            if (attr.HasFlag(FileAttributes.ReadOnly))
            {
                try
                {
                    File.SetAttributes(longPath, FileAttributes.Normal);
                }
                catch
                {
                    // Best effort
                }
            }

            File.Delete(longPath);
        }
    }

    /// <summary>
    /// Copies a file or directory safely, skipping reparse point directories to avoid cycles or escaping bounds.
    /// </summary>
    public static void SafeCopy(string sourcePath, string destinationPath, bool overwrite)
    {
        var srcLong = ToLongPath(sourcePath);
        var dstLong = ToLongPath(destinationPath);

        if (!TryGetAttributes(srcLong, out var attr))
            throw new FileNotFoundException("源文件或目录不存在。", StripLongPathPrefix(sourcePath));

        if (attr.HasFlag(FileAttributes.ReparsePoint))
        {
            throw new IOException("为安全起见，不支持直接复制符号链接或重解析点条目。");
        }

        var parentDir = Path.GetDirectoryName(StripLongPathPrefix(destinationPath));
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(ToLongPath(parentDir));
        }

        if (attr.HasFlag(FileAttributes.Directory))
        {
            if (overwrite && TryGetAttributes(dstLong, out _))
            {
                SafeDelete(destinationPath);
            }

            Directory.CreateDirectory(dstLong);

            foreach (var child in Directory.EnumerateFileSystemEntries(srcLong))
            {
                var childName = Path.GetFileName(StripLongPathPrefix(child));
                var childDst = Path.Combine(StripLongPathPrefix(destinationPath), childName);

                if (TryGetAttributes(child, out var childAttr) && childAttr.HasFlag(FileAttributes.ReparsePoint))
                {
                    // Never follow reparse points during recursive copy
                    continue;
                }

                SafeCopy(child, childDst, overwrite);
            }
        }
        else
        {
            if (overwrite && TryGetAttributes(dstLong, out var dstAttr))
            {
                if (dstAttr.HasFlag(FileAttributes.Directory))
                {
                    SafeDelete(destinationPath);
                }
                else if (dstAttr.HasFlag(FileAttributes.ReadOnly))
                {
                    File.SetAttributes(dstLong, FileAttributes.Normal);
                }
            }

            File.Copy(srcLong, dstLong, overwrite);
        }
    }

    public static void SafeMove(string sourcePath, string destinationPath)
    {
        var srcLong = ToLongPath(sourcePath);
        var dstLong = ToLongPath(destinationPath);

        if (!TryGetAttributes(srcLong, out var attr))
            throw new FileNotFoundException("源文件或目录不存在。", StripLongPathPrefix(sourcePath));

        var parentDir = Path.GetDirectoryName(StripLongPathPrefix(destinationPath));
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(ToLongPath(parentDir));
        }

        try
        {
            if (attr.HasFlag(FileAttributes.Directory))
            {
                Directory.Move(srcLong, dstLong);
            }
            else
            {
                File.Move(srcLong, dstLong);
            }
        }
        catch (IOException) when (!SameVolume(sourcePath, destinationPath))
        {
            // Cross-volume fallback
            SafeCopy(sourcePath, destinationPath, overwrite: true);
            SafeDelete(sourcePath);
        }
    }

    public static bool SameVolume(string pathA, string pathB)
    {
        var rootA = Path.GetPathRoot(StripLongPathPrefix(pathA));
        var rootB = Path.GetPathRoot(StripLongPathPrefix(pathB));
        return string.Equals(rootA, rootB, StringComparison.OrdinalIgnoreCase);
    }

    public static (long totalBytes, int childCount, int reparseSkipped) MeasureDirectory(string dirPath)
    {
        var longPath = ToLongPath(dirPath);
        long totalBytes = 0;
        int childCount = 0;
        int reparseSkipped = 0;

        if (!TryGetAttributes(longPath, out var rootAttr))
            return (0, 0, 0);

        if (!rootAttr.HasFlag(FileAttributes.Directory))
        {
            var fi = new FileInfo(longPath);
            return (fi.Length, 0, 0);
        }

        if (rootAttr.HasFlag(FileAttributes.ReparsePoint))
            return (0, 0, 1);

        var stack = new Stack<string>();
        stack.Push(longPath);

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            IEnumerable<string> entries;
            try
            {
                entries = Directory.EnumerateFileSystemEntries(current);
            }
            catch
            {
                continue;
            }

            foreach (var entry in entries)
            {
                if (!TryGetAttributes(entry, out var attr))
                    continue;

                if (attr.HasFlag(FileAttributes.ReparsePoint))
                {
                    reparseSkipped++;
                    continue;
                }

                childCount++;
                if (attr.HasFlag(FileAttributes.Directory))
                {
                    stack.Push(entry);
                }
                else
                {
                    try
                    {
                        totalBytes += new FileInfo(entry).Length;
                    }
                    catch
                    {
                        // Ignore unreadable file during measurement
                    }
                }
            }
        }

        return (totalBytes, childCount, reparseSkipped);
    }

    public static string GenerateUniqueRenamePath(string targetPath, bool isDirectory)
    {
        var clean = StripLongPathPrefix(targetPath);
        var dir = Path.GetDirectoryName(clean) ?? "";
        var baseName = isDirectory ? Path.GetFileName(clean) : Path.GetFileNameWithoutExtension(clean);
        var ext = isDirectory ? "" : Path.GetExtension(clean);

        for (int i = 1; i < 100_000; i++)
        {
            var candidateName = $"{baseName} ({i}){ext}";
            var candidate = Path.Combine(dir, candidateName);
            if (!PathExists(candidate))
            {
                return candidate;
            }
        }

        var guidFallback = Path.Combine(dir, $"{baseName}_{Guid.NewGuid():N}{ext}");
        return guidFallback;
    }
}
