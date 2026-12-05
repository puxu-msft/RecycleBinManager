using System.Buffers;
using System.Globalization;
using System.IO.Enumeration;
using System.Text;
using RecycleBinManager.Server.Models;

namespace RecycleBinManager.Server.Services;

public sealed record CapturedAuditTarget
{
    public required string ItemId { get; init; }
    public string OriginalPath { get; init; } = "";
    public string VolumeRoot { get; init; } = "";
    public string Sid { get; init; } = "";
    public required AuditTreeNode Node { get; init; }
}

public static class AuditTreeBuilder
{
    public const string VirtualMissingPathPrefix = "<未记录原路径>";

    private static readonly EnumerationOptions AuditEnumerationOptions = new()
    {
        AttributesToSkip = 0,
        IgnoreInaccessible = false,
        RecurseSubdirectories = false
    };

    private static readonly SearchValues<char> CsvEscapeChars = SearchValues.Create(",\"\r\n");
    private static readonly UTF8Encoding Utf8WithBom = new(encoderShouldEmitUTF8Identifier: true);

    /// <summary>
    /// Captures complete zero-content-read metadata and recursive directory tree for a RecycleItem
    /// BEFORE any destructive or moving operation mutates the disk.
    /// Strictly skips traversing into reparse points / symlinks / junctions.
    /// </summary>
    public static CapturedAuditTarget CaptureItemPreOperation(
        RecycleItem item,
        INativeFileMetadataProvider metadataProvider)
    {
        var leafName = ExtractLeafName(item);
        var winProvider = metadataProvider as WindowsNativeFileMetadataProvider;
        NativeEntryMetadataRaw rootMeta = default;
        bool hasRootMeta = false;
        string? rootLongPath = null;

        if (item.HasRFile && !string.IsNullOrWhiteSpace(item.RFilePath))
        {
            rootLongPath = PathSafety.ToLongPath(item.RFilePath);
            rootMeta = winProvider is not null
                ? winProvider.CollectMetadataRawLongPath(rootLongPath)
                : NativeEntryMetadataRaw.FromRecord(metadataProvider.CollectMetadata(item.RFilePath));
            hasRootMeta = true;
        }

        bool isReparse = (hasRootMeta && rootMeta.Exists && rootMeta.IsReparsePoint) || item.IsReparsePoint;
        bool isDir = hasRootMeta && rootMeta.Exists
            ? rootMeta.IsDirectory
            : item.EntryType == EntryType.Directory;

        AuditNodeKind nodeKind = isReparse
            ? AuditNodeKind.ReparsePoint
            : isDir
                ? AuditNodeKind.Directory
                : ((hasRootMeta && rootMeta.Exists) || item.EntryType == EntryType.File)
                    ? AuditNodeKind.File
                    : AuditNodeKind.Unknown;

        List<AuditTreeNode>? children = null;
        long totalSizeBytes;
        int? descFiles = null;
        int? descDirs = null;
        int? descReparse = null;
        string? metadataError = hasRootMeta ? rootMeta.Error : null;

        if (nodeKind == AuditNodeKind.Directory && hasRootMeta && rootMeta.Exists && rootLongPath is not null)
        {
            var walk = CaptureDirectoryChildrenIterative(rootLongPath, metadataProvider, winProvider);
            children = walk.Children.Count > 0 ? walk.Children : null;
            totalSizeBytes = walk.TotalBytes;
            descFiles = walk.FileCount;
            descDirs = walk.DirectoryCount;
            descReparse = walk.ReparsePointCount;
            if (!string.IsNullOrWhiteSpace(walk.Error))
            {
                metadataError = CombineErrors(metadataError, walk.Error);
            }
        }
        else if (nodeKind == AuditNodeKind.ReparsePoint)
        {
            totalSizeBytes = 0;
        }
        else if (hasRootMeta && rootMeta.Exists)
        {
            totalSizeBytes = rootMeta.SizeBytes;
        }
        else
        {
            totalSizeBytes = item.SizeBytes;
        }

        var node = new AuditTreeNode
        {
            Name = leafName,
            NodeKind = nodeKind,
            IsOperationTarget = true,
            IsReparsePoint = isReparse,
            SizeBytes = totalSizeBytes,
            RecordedSizeBytes = item.HasIFile ? item.SizeBytes : null,
            DescendantFileCount = descFiles,
            DescendantDirectoryCount = descDirs,
            DescendantReparsePointCount = descReparse,
            CreatedAtUtc = hasRootMeta ? rootMeta.CreatedAtUtc : null,
            LastWriteAtUtc = (hasRootMeta ? rootMeta.LastWriteAtUtc : null) ?? item.RFileLastWriteUtc,
            LastAccessAtUtc = hasRootMeta ? rootMeta.LastAccessAtUtc : null,
            DeletedAtUtc = item.DeletedAtUtc,
            Attributes = hasRootMeta ? FormatFileAttributes(rootMeta.Attributes) : null,
            Extension = nodeKind == AuditNodeKind.File
                ? (!string.IsNullOrEmpty(item.Extension) ? item.Extension : GetLowerExtensionOrNull(leafName))
                : null,
            HardLinkCount = hasRootMeta ? rootMeta.HardLinkCount : null,
            NativeIdentity = hasRootMeta ? rootMeta.NativeIdentity : null,
            ItemId = item.Id,
            VolumeRoot = item.VolumeRoot,
            FileSystem = item.FileSystem,
            Sid = item.Sid,
            AccountName = item.AccountName,
            IsSidResolved = item.IsSidResolved,
            RecycleKey = item.RecycleKey,
            IFileVersion = item.IFileVersion,
            HealthStatus = item.HealthStatus,
            HasIFile = item.HasIFile,
            HasRFile = item.HasRFile,
            IFilePath = item.IFilePath,
            RFilePath = item.RFilePath,
            MetadataError = metadataError,
            Children = children
        };

        return new CapturedAuditTarget
        {
            ItemId = item.Id,
            OriginalPath = item.OriginalPath,
            VolumeRoot = item.VolumeRoot,
            Sid = item.Sid,
            Node = node
        };
    }

    public static CapturedAuditTarget CreateMissingItemTarget(string itemId, string errorMessage)
    {
        return new CapturedAuditTarget
        {
            ItemId = itemId,
            OriginalPath = "",
            Node = new AuditTreeNode
            {
                Name = itemId,
                NodeKind = AuditNodeKind.Unknown,
                IsOperationTarget = true,
                ItemId = itemId,
                ResultStatus = "failed",
                ResultMessage = errorMessage
            }
        };
    }

    public static CapturedAuditTarget AttachResult(CapturedAuditTarget target, BatchItemResult result)
    {
        return target with
        {
            Node = target.Node with
            {
                ResultStatus = result.Status,
                OutputPath = result.OutputPath,
                ResultMessage = result.Message,
                RequiresElevation = result.RequiresElevation ? true : null
            }
        };
    }

    private readonly record struct DirectoryWalkResult(
        List<AuditTreeNode> Children,
        long TotalBytes,
        int FileCount,
        int DirectoryCount,
        int ReparsePointCount,
        string? Error);

    private readonly struct PendingSubDir
    {
        public required string LongPath { get; init; }
        public required string Name { get; init; }
        public required NativeEntryMetadataRaw Meta { get; init; }
    }

    private sealed class DirWorkFrame
    {
        public required string LongDirPath;
        public List<AuditTreeNode> Children = [];
        public List<PendingSubDir>? PendingSubDirs;
        public int NextSubDirIndex;
        public long TotalBytes;
        public int FileCount;
        public int DirectoryCount;
        public int ReparsePointCount;
        public string? EnumError;
        public bool Enumerated;
        public PendingSubDir? SelfInfo;
    }

    private static DirectoryWalkResult CaptureDirectoryChildrenIterative(
        string rootLongDir,
        INativeFileMetadataProvider metadataProvider,
        WindowsNativeFileMetadataProvider? winProvider)
    {
        var stack = new Stack<DirWorkFrame>(16);
        stack.Push(new DirWorkFrame { LongDirPath = rootLongDir });

        while (stack.Count > 0)
        {
            var frame = stack.Peek();
            if (!frame.Enumerated)
            {
                frame.Enumerated = true;
                try
                {
                    // Close the directory search handle before descending into child directories
                    // so concurrent OS handle usage stays O(1) regardless of tree depth.
                    var enumerable = new FileSystemEnumerable<(string LongPath, string Name)>(
                        frame.LongDirPath,
                        static (ref FileSystemEntry entry) => (entry.ToFullPath(), new string(entry.FileName)),
                        AuditEnumerationOptions);

                    foreach (var (childLongPath, childName) in enumerable)
                    {
                        if (string.IsNullOrEmpty(childName))
                            continue;

                        var meta = winProvider is not null
                            ? winProvider.CollectMetadataRawLongPath(childLongPath)
                            : NativeEntryMetadataRaw.FromRecord(
                                metadataProvider.CollectMetadata(PathSafety.StripLongPathPrefix(childLongPath)));

                        if (meta.IsReparsePoint)
                        {
                            // Strictly do NOT traverse into reparse points / symlinks / junctions
                            frame.ReparsePointCount++;
                            frame.Children.Add(new AuditTreeNode
                            {
                                Name = childName,
                                NodeKind = AuditNodeKind.ReparsePoint,
                                IsReparsePoint = true,
                                SizeBytes = 0,
                                CreatedAtUtc = meta.CreatedAtUtc,
                                LastWriteAtUtc = meta.LastWriteAtUtc,
                                LastAccessAtUtc = meta.LastAccessAtUtc,
                                Attributes = FormatFileAttributes(meta.Attributes),
                                HardLinkCount = meta.HardLinkCount,
                                NativeIdentity = meta.NativeIdentity,
                                MetadataError = meta.Error
                            });
                        }
                        else if (meta.IsDirectory)
                        {
                            frame.PendingSubDirs ??= [];
                            frame.PendingSubDirs.Add(new PendingSubDir
                            {
                                LongPath = childLongPath,
                                Name = childName,
                                Meta = meta
                            });
                        }
                        else
                        {
                            frame.FileCount++;
                            frame.TotalBytes += meta.SizeBytes;
                            frame.Children.Add(new AuditTreeNode
                            {
                                Name = childName,
                                NodeKind = AuditNodeKind.File,
                                SizeBytes = meta.SizeBytes,
                                CreatedAtUtc = meta.CreatedAtUtc,
                                LastWriteAtUtc = meta.LastWriteAtUtc,
                                LastAccessAtUtc = meta.LastAccessAtUtc,
                                Attributes = FormatFileAttributes(meta.Attributes),
                                Extension = GetLowerExtensionOrNull(childName),
                                HardLinkCount = meta.HardLinkCount,
                                NativeIdentity = meta.NativeIdentity,
                                MetadataError = meta.Error
                            });
                        }
                    }
                }
                catch (Exception ex)
                {
                    frame.EnumError = ex.Message;
                }
            }

            if (frame.PendingSubDirs is not null && frame.NextSubDirIndex < frame.PendingSubDirs.Count)
            {
                var nextSub = frame.PendingSubDirs[frame.NextSubDirIndex++];
                stack.Push(new DirWorkFrame
                {
                    LongDirPath = nextSub.LongPath,
                    SelfInfo = nextSub
                });
                continue;
            }

            stack.Pop();
            if (frame.Children.Count > 1)
            {
                frame.Children.Sort(CompareTreeNodes);
            }

            if (frame.SelfInfo is null)
            {
                return new DirectoryWalkResult(
                    frame.Children,
                    frame.TotalBytes,
                    frame.FileCount,
                    frame.DirectoryCount,
                    frame.ReparsePointCount,
                    frame.EnumError);
            }

            var self = frame.SelfInfo.Value;
            var parent = stack.Peek();
            parent.DirectoryCount += 1 + frame.DirectoryCount;
            parent.FileCount += frame.FileCount;
            parent.ReparsePointCount += frame.ReparsePointCount;
            parent.TotalBytes += frame.TotalBytes;

            parent.Children.Add(new AuditTreeNode
            {
                Name = self.Name,
                NodeKind = AuditNodeKind.Directory,
                SizeBytes = frame.TotalBytes,
                DescendantFileCount = frame.FileCount,
                DescendantDirectoryCount = frame.DirectoryCount,
                DescendantReparsePointCount = frame.ReparsePointCount,
                CreatedAtUtc = self.Meta.CreatedAtUtc,
                LastWriteAtUtc = self.Meta.LastWriteAtUtc,
                LastAccessAtUtc = self.Meta.LastAccessAtUtc,
                Attributes = FormatFileAttributes(self.Meta.Attributes),
                HardLinkCount = self.Meta.HardLinkCount,
                NativeIdentity = self.Meta.NativeIdentity,
                MetadataError = CombineErrors(self.Meta.Error, frame.EnumError),
                Children = frame.Children.Count > 0 ? frame.Children : null
            });
        }

        return new DirectoryWalkResult([], 0, 0, 0, 0, null);
    }

    private static string? FormatFileAttributes(FileAttributes? attrs)
    {
        if (!attrs.HasValue) return null;
        return attrs.Value switch
        {
            FileAttributes.Archive => "Archive",
            FileAttributes.Directory => "Directory",
            FileAttributes.Normal => "Normal",
            FileAttributes.ReadOnly => "ReadOnly",
            FileAttributes.Hidden => "Hidden",
            FileAttributes.ReadOnly | FileAttributes.Archive => "ReadOnly, Archive",
            FileAttributes.Hidden | FileAttributes.Archive => "Hidden, Archive",
            FileAttributes.System | FileAttributes.Archive => "System, Archive",
            FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.Archive => "ReadOnly, Hidden, Archive",
            FileAttributes.Archive | FileAttributes.NotContentIndexed => "Archive, NotContentIndexed",
            FileAttributes.ReadOnly | FileAttributes.Archive | FileAttributes.NotContentIndexed => "ReadOnly, Archive, NotContentIndexed",
            FileAttributes.Hidden | FileAttributes.Directory => "Hidden, Directory",
            FileAttributes.Hidden | FileAttributes.System | FileAttributes.Directory => "Hidden, System, Directory",
            FileAttributes.Directory | FileAttributes.NotContentIndexed => "Directory, NotContentIndexed",
            FileAttributes.Directory | FileAttributes.ReparsePoint => "Directory, ReparsePoint",
            FileAttributes.Directory | FileAttributes.Archive => "Directory, Archive",
            _ => attrs.Value.ToString()
        };
    }

    private static string? GetLowerExtensionOrNull(string name)
    {
        var extSpan = Path.GetExtension(name.AsSpan());
        if (extSpan.IsEmpty) return null;

        if (extSpan.Length <= 32)
        {
            Span<char> lower = stackalloc char[extSpan.Length];
            extSpan.ToLowerInvariant(lower);
            return new string(lower);
        }

        return new string(extSpan).ToLowerInvariant();
    }

    private sealed class PrefixTrieBuilderNode
    {
        public required string Segment { get; init; }
        public bool IsVirtualPrefix { get; init; }
        public Dictionary<string, PrefixTrieBuilderNode> PrefixChildren { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<AuditTreeNode> TargetChildren { get; } = [];
    }

    /// <summary>
    /// Organizes captured targets into a radix-compressed prefix tree so shared ancestor paths
    /// are stored once and child nodes store only relative names.
    /// </summary>
    public static List<AuditTreeNode> BuildPrefixCompressedRoots(IReadOnlyList<CapturedAuditTarget> targets)
    {
        if (targets.Count == 0)
            return [];

        var rootPrefixes = new Dictionary<string, PrefixTrieBuilderNode>(StringComparer.OrdinalIgnoreCase);
        var rootTargets = new List<AuditTreeNode>();

        foreach (var target in targets)
        {
            var (parentSegments, leafName, isVirtual) = SplitLogicalPath(target.OriginalPath, target.Node.Name);
            var targetNode = target.Node.Name == leafName ? target.Node : target.Node with { Name = leafName };

            if (parentSegments.Count == 0)
            {
                rootTargets.Add(targetNode);
                continue;
            }

            var firstSeg = parentSegments[0];
            if (!rootPrefixes.TryGetValue(firstSeg, out var current))
            {
                current = new PrefixTrieBuilderNode
                {
                    Segment = firstSeg,
                    IsVirtualPrefix = isVirtual
                };
                rootPrefixes[firstSeg] = current;
            }

            for (int i = 1; i < parentSegments.Count; i++)
            {
                var seg = parentSegments[i];
                if (!current.PrefixChildren.TryGetValue(seg, out var next))
                {
                    next = new PrefixTrieBuilderNode { Segment = seg };
                    current.PrefixChildren[seg] = next;
                }
                current = next;
            }

            current.TargetChildren.Add(targetNode);
        }

        var result = new List<AuditTreeNode>();
        foreach (var prefixRoot in rootPrefixes.Values)
        {
            result.Add(CompressPrefixNode(prefixRoot));
        }

        result.AddRange(rootTargets);
        result.Sort(CompareTreeNodes);
        return result;
    }

    private static AuditTreeNode CompressPrefixNode(PrefixTrieBuilderNode node)
    {
        // Radix compression: merge linear chains of pure non-virtual prefix nodes
        var current = node;
        StringBuilder? mergedSb = null;

        while (!current.IsVirtualPrefix &&
               current.TargetChildren.Count == 0 &&
               current.PrefixChildren.Count == 1)
        {
            PrefixTrieBuilderNode? onlyChild = null;
            foreach (var v in current.PrefixChildren.Values)
            {
                onlyChild = v;
                break;
            }
            if (onlyChild is null || onlyChild.IsVirtualPrefix)
                break;

            if (mergedSb is null)
            {
                mergedSb = new StringBuilder(node.Segment.Length + onlyChild.Segment.Length + 32);
                mergedSb.Append(node.Segment);
            }

            if (mergedSb.Length > 0 && mergedSb[^1] != '\\')
                mergedSb.Append('\\');
            mergedSb.Append(onlyChild.Segment);
            current = onlyChild;
        }

        var mergedName = mergedSb is not null ? mergedSb.ToString() : node.Segment;

        var children = new List<AuditTreeNode>(current.PrefixChildren.Count + current.TargetChildren.Count);
        foreach (var prefixChild in current.PrefixChildren.Values)
        {
            children.Add(CompressPrefixNode(prefixChild));
        }

        children.AddRange(current.TargetChildren);
        if (children.Count > 1)
            children.Sort(CompareTreeNodes);

        long aggregateSize = 0;
        for (int i = 0; i < children.Count; i++)
        {
            aggregateSize += children[i].SizeBytes;
        }

        return new AuditTreeNode
        {
            Name = mergedName,
            NodeKind = AuditNodeKind.Prefix,
            IsVirtualPrefix = node.IsVirtualPrefix,
            SizeBytes = aggregateSize,
            Children = children
        };
    }

    public static (List<string> ParentSegments, string LeafName, bool IsVirtualPrefix) SplitLogicalPath(
        string? originalPath,
        string fallbackLeafName)
    {
        if (string.IsNullOrWhiteSpace(originalPath))
        {
            return ([VirtualMissingPathPrefix], string.IsNullOrWhiteSpace(fallbackLeafName) ? "(未知)" : fallbackLeafName, true);
        }

        var cleaned = PathSafety.StripLongPathPrefix(originalPath).Trim();
        // Normalize forward slashes to backslashes for consistent Windows logical path storage
        if (cleaned.Contains('/'))
        {
            cleaned = cleaned.Replace('/', '\\');
        }

        var segments = new List<string>();

        if (cleaned.StartsWith(@"\\", StringComparison.Ordinal))
        {
            // UNC path: \\server\share\dir\file
            var rest = cleaned.TrimStart('\\');
            var parts = rest.Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
            {
                segments.Add(@"\\" + parts[0] + @"\" + parts[1]);
                for (int i = 2; i < parts.Length; i++)
                    segments.Add(parts[i]);
            }
            else if (parts.Length == 1)
            {
                segments.Add(@"\\" + parts[0]);
            }
        }
        else
        {
            var trimmed = cleaned.TrimEnd('\\');
            if (string.IsNullOrEmpty(trimmed))
            {
                return ([VirtualMissingPathPrefix], fallbackLeafName, true);
            }

            var parts = trimmed.Split('\\', StringSplitOptions.RemoveEmptyEntries);
            segments.AddRange(parts);
        }

        if (segments.Count == 0)
        {
            return ([VirtualMissingPathPrefix], fallbackLeafName, true);
        }

        if (segments.Count == 1)
        {
            return ([], segments[0], false);
        }

        var leaf = segments[^1];
        var parents = segments.GetRange(0, segments.Count - 1);
        return (parents, leaf, false);
    }

    public static string JoinPathSegment(string? parentPath, string childName)
    {
        if (string.IsNullOrEmpty(parentPath))
            return childName;
        if (string.IsNullOrEmpty(childName))
            return parentPath;
        if (parentPath.EndsWith('\\'))
            return parentPath + childName;
        return parentPath + @"\" + childName;
    }

    public static (int TotalNodes, int Files, int Directories, int ReparsePoints, long TotalSizeBytes) ComputeTreeStats(
        IReadOnlyList<AuditTreeNode> roots)
    {
        int totalNodes = 0;
        int files = 0;
        int dirs = 0;
        int reparse = 0;
        long totalSize = 0;

        if (roots.Count == 0)
            return (0, 0, 0, 0, 0);

        var stack = new Stack<AuditTreeNode>(Math.Max(roots.Count, 16));
        for (int i = roots.Count - 1; i >= 0; i--)
            stack.Push(roots[i]);

        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (node.NodeKind != AuditNodeKind.Prefix)
            {
                totalNodes++;
                switch (node.NodeKind)
                {
                    case AuditNodeKind.File:
                        files++;
                        totalSize += node.SizeBytes;
                        break;
                    case AuditNodeKind.Directory:
                        dirs++;
                        // If a directory target has no $R / no expanded children, still account for its recorded size
                        if (node.IsOperationTarget && (node.Children is null || node.Children.Count == 0) && node.SizeBytes > 0)
                        {
                            totalSize += node.SizeBytes;
                        }
                        break;
                    case AuditNodeKind.ReparsePoint:
                        reparse++;
                        break;
                    default:
                        if (node.IsOperationTarget && node.SizeBytes > 0)
                            totalSize += node.SizeBytes;
                        break;
                }
            }

            if (node.Children is { Count: > 0 } children)
            {
                for (int i = children.Count - 1; i >= 0; i--)
                    stack.Push(children[i]);
            }
        }

        return (totalNodes, files, dirs, reparse, totalSize);
    }

    public static List<AuditFlattenedRow> FlattenTree(AuditRecordDetail detail)
    {
        var summary = detail.Summary;
        int estimatedCount = summary.TotalNodeCount > 0 ? summary.TotalNodeCount : 16;
        var rows = new List<AuditFlattenedRow>(estimatedCount);

        if (detail.Roots.Count == 0)
            return rows;

        var stack = new Stack<(AuditTreeNode Node, string? ParentPath, AuditTreeNode? EnclosingTarget)>(Math.Max(detail.Roots.Count, 16));
        for (int i = detail.Roots.Count - 1; i >= 0; i--)
            stack.Push((detail.Roots[i], null, null));

        while (stack.Count > 0)
        {
            var (node, parentPath, enclosingTarget) = stack.Pop();
            var currentPath = JoinPathSegment(parentPath, node.Name);
            var activeTarget = node.IsOperationTarget ? node : enclosingTarget;

            if (node.NodeKind != AuditNodeKind.Prefix)
            {
                rows.Add(new AuditFlattenedRow
                {
                    AuditId = summary.AuditId,
                    OperationType = summary.OperationType,
                    StartedAtUtc = summary.StartedAtUtc,
                    ActorUser = summary.ActorUser,
                    IsAdministrator = summary.IsAdministrator,
                    NodeKind = node.NodeKind,
                    IsOperationTarget = node.IsOperationTarget,
                    FullLogicalPath = currentPath,
                    Name = node.Name,
                    SizeBytes = node.SizeBytes,
                    RecordedSizeBytes = node.RecordedSizeBytes,
                    DescendantFileCount = node.DescendantFileCount,
                    DescendantDirectoryCount = node.DescendantDirectoryCount,
                    DescendantReparsePointCount = node.DescendantReparsePointCount,
                    CreatedAtUtc = node.CreatedAtUtc,
                    LastWriteAtUtc = node.LastWriteAtUtc,
                    LastAccessAtUtc = node.LastAccessAtUtc,
                    DeletedAtUtc = node.DeletedAtUtc ?? activeTarget?.DeletedAtUtc,
                    Attributes = node.Attributes,
                    IsReparsePoint = node.IsReparsePoint,
                    Extension = node.Extension,
                    HardLinkCount = node.HardLinkCount,
                    NativeIdentity = node.NativeIdentity,
                    ItemId = node.ItemId ?? activeTarget?.ItemId,
                    VolumeRoot = node.VolumeRoot ?? activeTarget?.VolumeRoot,
                    FileSystem = node.FileSystem ?? activeTarget?.FileSystem,
                    Sid = node.Sid ?? activeTarget?.Sid,
                    AccountName = node.AccountName ?? activeTarget?.AccountName,
                    RecycleKey = node.RecycleKey ?? activeTarget?.RecycleKey,
                    IFileVersion = node.IFileVersion ?? activeTarget?.IFileVersion,
                    HealthStatus = node.HealthStatus ?? activeTarget?.HealthStatus,
                    ResultStatus = node.ResultStatus ?? activeTarget?.ResultStatus,
                    OutputPath = node.OutputPath ?? activeTarget?.OutputPath,
                    ResultMessage = node.ResultMessage ?? activeTarget?.ResultMessage,
                    RequiresElevation = node.RequiresElevation ?? activeTarget?.RequiresElevation,
                    MetadataError = node.MetadataError
                });
            }

            if (node.Children is { Count: > 0 } children)
            {
                for (int i = children.Count - 1; i >= 0; i--)
                    stack.Push((children[i], currentPath, activeTarget));
            }
        }

        return rows;
    }

    private const string AuditCsvHeader = "审计ID,操作类型,操作时间(UTC),执行用户,管理员权限,节点类型,是否操作目标,完整逻辑路径,名称,大小(字节),$I记录大小(字节),子文件数,子目录数,子重解析点数,创建时间(UTC),修改时间(UTC),访问时间(UTC),回收站删除时间(UTC),文件属性,重解析点,扩展名,硬链接数,原生标识类型,卷序列号,原生FileId,卷,文件系统,用户SID,账户名,$I/$R键,$I版本,健康状态,执行结果,输出路径,结果消息,需提权,元数据错误";

    /// <summary>
    /// Streams flattened CSV directly from the prefix-compressed tree without allocating
    /// intermediate AuditFlattenedRow lists, StringBuilders, or large byte[] buffers.
    /// </summary>
    public static void WriteFlattenedCsvToStream(AuditRecordDetail detail, Stream destination)
    {
        using var sw = new StreamWriter(destination, Utf8WithBom, bufferSize: 16384, leaveOpen: true);
        sw.WriteLine(AuditCsvHeader);

        Span<char> numBuf = stackalloc char[32];
        Span<char> dateBuf = stackalloc char[40];

        var summary = detail.Summary;
        var startedAtStr = summary.StartedAtUtc.ToString("O", CultureInfo.InvariantCulture);
        var opStr = OpTypeToString(summary.OperationType);
        var isAdminStr = summary.IsAdministrator ? "true" : "false";
        int emittedRows = 0;

        if (detail.Roots.Count > 0)
        {
            var stack = new Stack<(AuditTreeNode Node, string? ParentPath, AuditTreeNode? EnclosingTarget)>(Math.Max(detail.Roots.Count, 16));
            for (int i = detail.Roots.Count - 1; i >= 0; i--)
                stack.Push((detail.Roots[i], null, null));

            while (stack.Count > 0)
            {
                var (node, parentPath, enclosingTarget) = stack.Pop();
                var activeTarget = node.IsOperationTarget ? node : enclosingTarget;
                bool hasChildren = node.Children is { Count: > 0 };

                if (node.NodeKind != AuditNodeKind.Prefix)
                {
                    WriteAuditCsvNodeRow(sw, summary, opStr, startedAtStr, isAdminStr, node, activeTarget, parentPath, numBuf, dateBuf);
                    emittedRows++;
                }

                if (hasChildren)
                {
                    var currentPath = JoinPathSegment(parentPath, node.Name);
                    var children = node.Children!;
                    for (int i = children.Count - 1; i >= 0; i--)
                        stack.Push((children[i], currentPath, activeTarget));
                }
            }
        }

        if (emittedRows == 0)
        {
            WriteAuditCsvEmptyOperationRow(sw, summary, opStr, startedAtStr, isAdminStr);
        }

        sw.Flush();
    }

    public static async Task WriteFlattenedCsvToStreamAsync(
        AuditRecordDetail detail,
        Stream destination,
        CancellationToken cancellationToken = default)
    {
        const int flushThresholdBytes = 16384;
        using var chunk = new MemoryStream(flushThresholdBytes * 2);
        using var sw = new StreamWriter(chunk, Utf8WithBom, bufferSize: 8192, leaveOpen: true);

        sw.WriteLine(AuditCsvHeader);

        var numBuf = new char[32];
        var dateBuf = new char[40];
        var summary = detail.Summary;
        var startedAtStr = summary.StartedAtUtc.ToString("O", CultureInfo.InvariantCulture);
        var opStr = OpTypeToString(summary.OperationType);
        var isAdminStr = summary.IsAdministrator ? "true" : "false";
        int emittedRows = 0;

        if (detail.Roots.Count > 0)
        {
            var stack = new Stack<(AuditTreeNode Node, string? ParentPath, AuditTreeNode? EnclosingTarget)>(Math.Max(detail.Roots.Count, 16));
            for (int i = detail.Roots.Count - 1; i >= 0; i--)
                stack.Push((detail.Roots[i], null, null));

            while (stack.Count > 0)
            {
                var (node, parentPath, enclosingTarget) = stack.Pop();
                var activeTarget = node.IsOperationTarget ? node : enclosingTarget;
                bool hasChildren = node.Children is { Count: > 0 };

                if (node.NodeKind != AuditNodeKind.Prefix)
                {
                    WriteAuditCsvNodeRow(sw, summary, opStr, startedAtStr, isAdminStr, node, activeTarget, parentPath, numBuf, dateBuf);
                    emittedRows++;

                    if (chunk.Position >= flushThresholdBytes)
                    {
                        sw.Flush();
                        await destination.WriteAsync(chunk.GetBuffer().AsMemory(0, (int)chunk.Position), cancellationToken);
                        chunk.SetLength(0);
                    }
                }

                if (hasChildren)
                {
                    var currentPath = JoinPathSegment(parentPath, node.Name);
                    var children = node.Children!;
                    for (int i = children.Count - 1; i >= 0; i--)
                        stack.Push((children[i], currentPath, activeTarget));
                }
            }
        }

        if (emittedRows == 0)
        {
            WriteAuditCsvEmptyOperationRow(sw, summary, opStr, startedAtStr, isAdminStr);
        }

        sw.Flush();
        if (chunk.Position > 0)
        {
            await destination.WriteAsync(chunk.GetBuffer().AsMemory(0, (int)chunk.Position), cancellationToken);
        }
    }

    private static void WriteAuditCsvEmptyOperationRow(
        StreamWriter sw,
        AuditRecordSummary s,
        string opStr,
        string startedAtStr,
        string isAdminStr)
    {
        // Emit single operation-level row with exact 37 columns (e.g. elevate audit record)
        WriteCsvField(sw, s.AuditId); sw.Write(',');
        sw.Write(opStr); sw.Write(',');
        sw.Write(startedAtStr); sw.Write(',');
        WriteCsvField(sw, s.ActorUser); sw.Write(',');
        sw.Write(isAdminStr); sw.Write(',');
        sw.Write("operation,true,,,0,,,,,,,,,,,,,,,,,,,,,,,");
        sw.Write(StatusToString(s.Status)); sw.Write(",,");
        WriteCsvField(sw, s.RequestParameters?.Message); sw.Write(',');
        sw.Write(s.RequiresElevation ? "true" : "false"); sw.Write(',');
        sw.WriteLine();
    }

    private static void WriteAuditCsvNodeRow(
        StreamWriter sw,
        AuditRecordSummary summary,
        string opStr,
        string startedAtStr,
        string isAdminStr,
        AuditTreeNode node,
        AuditTreeNode? activeTarget,
        string? parentPath,
        Span<char> numBuf,
        Span<char> dateBuf)
    {
        WriteCsvField(sw, summary.AuditId); sw.Write(',');
        sw.Write(opStr); sw.Write(',');
        sw.Write(startedAtStr); sw.Write(',');
        WriteCsvField(sw, summary.ActorUser); sw.Write(',');
        sw.Write(isAdminStr); sw.Write(',');
        sw.Write(NodeKindToString(node.NodeKind)); sw.Write(',');
        sw.Write(node.IsOperationTarget ? "true" : "false"); sw.Write(',');
        WriteCsvJoinedPathField(sw, parentPath, node.Name); sw.Write(',');
        WriteCsvField(sw, node.Name); sw.Write(',');
        WriteLong(sw, node.SizeBytes, numBuf); sw.Write(',');
        if (node.RecordedSizeBytes.HasValue) WriteLong(sw, node.RecordedSizeBytes.Value, numBuf); sw.Write(',');
        if (node.DescendantFileCount.HasValue) WriteInt(sw, node.DescendantFileCount.Value, numBuf); sw.Write(',');
        if (node.DescendantDirectoryCount.HasValue) WriteInt(sw, node.DescendantDirectoryCount.Value, numBuf); sw.Write(',');
        if (node.DescendantReparsePointCount.HasValue) WriteInt(sw, node.DescendantReparsePointCount.Value, numBuf); sw.Write(',');
        WriteUtc(sw, node.CreatedAtUtc, dateBuf); sw.Write(',');
        WriteUtc(sw, node.LastWriteAtUtc, dateBuf); sw.Write(',');
        WriteUtc(sw, node.LastAccessAtUtc, dateBuf); sw.Write(',');
        WriteUtc(sw, node.DeletedAtUtc ?? activeTarget?.DeletedAtUtc, dateBuf); sw.Write(',');
        WriteCsvField(sw, node.Attributes); sw.Write(',');
        sw.Write(node.IsReparsePoint ? "true" : "false"); sw.Write(',');
        WriteCsvField(sw, node.Extension); sw.Write(',');
        if (node.HardLinkCount.HasValue) WriteUInt(sw, node.HardLinkCount.Value, numBuf); sw.Write(',');
        WriteCsvField(sw, node.NativeIdentity?.Kind); sw.Write(',');
        WriteCsvField(sw, node.NativeIdentity?.VolumeSerialNumber); sw.Write(',');
        WriteCsvField(sw, node.NativeIdentity?.FileId); sw.Write(',');
        WriteCsvField(sw, node.VolumeRoot ?? activeTarget?.VolumeRoot); sw.Write(',');
        WriteCsvField(sw, node.FileSystem ?? activeTarget?.FileSystem); sw.Write(',');
        WriteCsvField(sw, node.Sid ?? activeTarget?.Sid); sw.Write(',');
        WriteCsvField(sw, node.AccountName ?? activeTarget?.AccountName); sw.Write(',');
        WriteCsvField(sw, node.RecycleKey ?? activeTarget?.RecycleKey); sw.Write(',');
        var iVer = node.IFileVersion ?? activeTarget?.IFileVersion;
        if (iVer.HasValue) WriteInt(sw, iVer.Value, numBuf); sw.Write(',');
        var health = node.HealthStatus ?? activeTarget?.HealthStatus;
        if (health.HasValue) sw.Write(HealthToString(health.Value)); sw.Write(',');
        WriteCsvField(sw, node.ResultStatus ?? activeTarget?.ResultStatus); sw.Write(',');
        WriteCsvField(sw, node.OutputPath ?? activeTarget?.OutputPath); sw.Write(',');
        WriteCsvField(sw, node.ResultMessage ?? activeTarget?.ResultMessage); sw.Write(',');
        var reqElev = node.RequiresElevation ?? activeTarget?.RequiresElevation;
        if (reqElev == true) sw.Write("true");
        else if (reqElev == false) sw.Write("false");
        sw.Write(',');
        WriteCsvField(sw, node.MetadataError);
        sw.WriteLine();
    }

    private static void WriteLong(StreamWriter sw, long val, Span<char> buf)
    {
        if (val.TryFormat(buf, out int len, provider: CultureInfo.InvariantCulture))
            sw.Write(buf[..len]);
    }

    private static void WriteInt(StreamWriter sw, int val, Span<char> buf)
    {
        if (val.TryFormat(buf, out int len, provider: CultureInfo.InvariantCulture))
            sw.Write(buf[..len]);
    }

    private static void WriteUInt(StreamWriter sw, uint val, Span<char> buf)
    {
        if (val.TryFormat(buf, out int len, provider: CultureInfo.InvariantCulture))
            sw.Write(buf[..len]);
    }

    private static void WriteUtc(StreamWriter sw, DateTimeOffset? val, Span<char> buf)
    {
        if (val.HasValue && val.Value.ToUniversalTime().TryFormat(buf, out int len, "O", CultureInfo.InvariantCulture))
            sw.Write(buf[..len]);
    }

    private static void WriteCsvJoinedPathField(StreamWriter sw, string? parentPath, string childName)
    {
        if (string.IsNullOrEmpty(parentPath))
        {
            WriteCsvField(sw, childName);
            return;
        }
        if (string.IsNullOrEmpty(childName))
        {
            WriteCsvField(sw, parentPath);
            return;
        }

        var parentSpan = parentPath.AsSpan();
        var childSpan = childName.AsSpan();
        bool needSep = parentSpan[^1] != '\\';
        bool needsQuotes = parentSpan.IndexOfAny(CsvEscapeChars) >= 0 || childSpan.IndexOfAny(CsvEscapeChars) >= 0;

        if (!needsQuotes)
        {
            sw.Write(parentSpan);
            if (needSep) sw.Write('\\');
            sw.Write(childSpan);
            return;
        }

        sw.Write('"');
        WriteCsvQuotedBody(sw, parentSpan);
        if (needSep) sw.Write('\\');
        WriteCsvQuotedBody(sw, childSpan);
        sw.Write('"');
    }

    private static void WriteCsvQuotedBody(StreamWriter sw, ReadOnlySpan<char> span)
    {
        int start = 0;
        while (start < span.Length)
        {
            int quoteRel = span[start..].IndexOf('"');
            if (quoteRel < 0)
            {
                sw.Write(span[start..]);
                break;
            }
            if (quoteRel > 0)
            {
                sw.Write(span.Slice(start, quoteRel));
            }
            sw.Write("\"\"");
            start += quoteRel + 1;
        }
    }

    private static void WriteCsvField(StreamWriter sw, string? value)
    {
        if (string.IsNullOrEmpty(value)) return;
        var span = value.AsSpan();
        if (span.IndexOfAny(CsvEscapeChars) < 0)
        {
            sw.Write(span);
            return;
        }

        sw.Write('"');
        WriteCsvQuotedBody(sw, span);
        sw.Write('"');
    }

    private static string OpTypeToString(AuditOperationType op) => op switch
    {
        AuditOperationType.Delete => "delete",
        AuditOperationType.Restore => "restore",
        AuditOperationType.Extract => "extract",
        AuditOperationType.Elevate => "elevate",
        _ => op.ToString().ToLowerInvariant()
    };

    private static string StatusToString(AuditRecordStatus st) => st switch
    {
        AuditRecordStatus.Succeeded => "succeeded",
        AuditRecordStatus.Partial => "partial",
        AuditRecordStatus.Failed => "failed",
        AuditRecordStatus.Skipped => "skipped",
        AuditRecordStatus.Accepted => "accepted",
        AuditRecordStatus.Rejected => "rejected",
        _ => st.ToString().ToLowerInvariant()
    };

    private static string NodeKindToString(AuditNodeKind kind) => kind switch
    {
        AuditNodeKind.Prefix => "prefix",
        AuditNodeKind.File => "file",
        AuditNodeKind.Directory => "directory",
        AuditNodeKind.ReparsePoint => "reparse_point",
        _ => "unknown"
    };

    private static string HealthToString(ItemHealthStatus status) => status switch
    {
        ItemHealthStatus.Normal => "normal",
        ItemHealthStatus.OrphanI => "orphan_i",
        ItemHealthStatus.OrphanR => "orphan_r",
        ItemHealthStatus.CorruptedI => "corrupted_i",
        _ => "normal"
    };

    /// <summary>
    /// Filters a prefix-compressed tree by keyword, retaining matching nodes and their ancestor chain.
    /// </summary>
    public static (List<AuditTreeNode> FilteredRoots, int MatchedCount) FilterTree(
        IReadOnlyList<AuditTreeNode> roots,
        string? search)
    {
        if (string.IsNullOrWhiteSpace(search))
            return (roots.ToList(), 0);

        var query = search.Trim();
        int matched = 0;

        AuditTreeNode? FilterNode(AuditTreeNode node, string? parentPath)
        {
            var fullPath = JoinPathSegment(parentPath, node.Name);
            bool selfMatches = node.NodeKind != AuditNodeKind.Prefix && NodeMatches(node, fullPath, query);
            if (selfMatches)
                matched++;

            List<AuditTreeNode>? keptChildren = null;
            if (node.Children is not null && node.Children.Count > 0)
            {
                foreach (var child in node.Children)
                {
                    var filteredChild = FilterNode(child, fullPath);
                    if (filteredChild is not null)
                    {
                        keptChildren ??= [];
                        keptChildren.Add(filteredChild);
                    }
                }
            }

            if (selfMatches || (keptChildren is not null && keptChildren.Count > 0))
            {
                return node with { Children = keptChildren };
            }

            return null;
        }

        var result = new List<AuditTreeNode>();
        foreach (var root in roots)
        {
            var kept = FilterNode(root, null);
            if (kept is not null)
                result.Add(kept);
        }

        return (result, matched);
    }

    public static bool TreeContainsKeyword(IReadOnlyList<AuditTreeNode> roots, string keyword)
    {
        if (string.IsNullOrWhiteSpace(keyword))
            return true;

        if (roots.Count == 0)
            return false;

        var query = keyword.Trim();
        var stack = new Stack<(AuditTreeNode Node, string? ParentPath)>(Math.Max(roots.Count, 16));
        for (int i = roots.Count - 1; i >= 0; i--)
            stack.Push((roots[i], null));

        while (stack.Count > 0)
        {
            var (node, parentPath) = stack.Pop();
            var fullPath = JoinPathSegment(parentPath, node.Name);
            if (node.NodeKind != AuditNodeKind.Prefix && NodeMatches(node, fullPath, query))
                return true;

            if (node.Children is { Count: > 0 } children)
            {
                for (int i = children.Count - 1; i >= 0; i--)
                    stack.Push((children[i], fullPath));
            }
        }

        return false;
    }

    private static bool NodeMatches(AuditTreeNode node, string fullPath, string query)
    {
        return ContainsIgnoreCase(fullPath, query)
            || ContainsIgnoreCase(node.Name, query)
            || ContainsIgnoreCase(node.RecycleKey, query)
            || ContainsIgnoreCase(node.ItemId, query)
            || ContainsIgnoreCase(node.AccountName, query)
            || ContainsIgnoreCase(node.Sid, query)
            || ContainsIgnoreCase(node.OutputPath, query)
            || ContainsIgnoreCase(node.ResultMessage, query)
            || ContainsIgnoreCase(node.NativeIdentity?.FileId, query)
            || ContainsIgnoreCase(node.NativeIdentity?.VolumeSerialNumber, query);
    }

    private static bool ContainsIgnoreCase(string? value, string query)
    {
        return !string.IsNullOrEmpty(value) && value.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private static string ExtractLeafName(RecycleItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.OriginalName))
            return item.OriginalName;
        if (!string.IsNullOrWhiteSpace(item.OriginalPath))
        {
            var trimmed = PathSafety.StripLongPathPrefix(item.OriginalPath).TrimEnd('\\', '/');
            var name = Path.GetFileName(trimmed);
            if (!string.IsNullOrEmpty(name))
                return name;
        }
        return $"$R{item.RecycleKey}";
    }

    private static int CompareTreeNodes(AuditTreeNode a, AuditTreeNode b)
    {
        int Rank(AuditNodeKind k) => k switch
        {
            AuditNodeKind.Prefix => 0,
            AuditNodeKind.Directory => 1,
            AuditNodeKind.ReparsePoint => 2,
            AuditNodeKind.File => 3,
            _ => 4
        };

        int cmp = Rank(a.NodeKind).CompareTo(Rank(b.NodeKind));
        if (cmp != 0) return cmp;
        cmp = StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
        if (cmp != 0) return cmp;
        return StringComparer.Ordinal.Compare(a.RecycleKey ?? a.ItemId, b.RecycleKey ?? b.ItemId);
    }

    private static string? CombineErrors(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a)) return string.IsNullOrWhiteSpace(b) ? null : b;
        if (string.IsNullOrWhiteSpace(b)) return a;
        return $"{a}; {b}";
    }
}
