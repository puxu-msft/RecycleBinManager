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
        NativeEntryMetadata? rootMeta = null;

        if (item.HasRFile && !string.IsNullOrWhiteSpace(item.RFilePath))
        {
            rootMeta = metadataProvider.CollectMetadata(item.RFilePath);
        }

        bool isReparse = (rootMeta?.Exists == true && rootMeta.IsReparsePoint) || item.IsReparsePoint;
        bool isDir = rootMeta?.Exists == true
            ? rootMeta.IsDirectory
            : item.EntryType == EntryType.Directory;

        AuditNodeKind nodeKind = isReparse
            ? AuditNodeKind.ReparsePoint
            : isDir
                ? AuditNodeKind.Directory
                : (rootMeta?.Exists == true || item.EntryType == EntryType.File)
                    ? AuditNodeKind.File
                    : AuditNodeKind.Unknown;

        List<AuditTreeNode>? children = null;
        long totalSizeBytes;
        int? descFiles = null;
        int? descDirs = null;
        int? descReparse = null;
        string? metadataError = rootMeta?.Error;

        if (nodeKind == AuditNodeKind.Directory && rootMeta?.Exists == true && !string.IsNullOrWhiteSpace(item.RFilePath))
        {
            var walk = CaptureDirectoryChildren(item.RFilePath, metadataProvider);
            children = walk.Children.Count > 0 ? walk.Children : null;
            totalSizeBytes = walk.TotalBytes;
            descFiles = walk.FileCount;
            descDirs = walk.DirectoryCount;
            descReparse = walk.ReparsePointCount;
            if (!string.IsNullOrWhiteSpace(walk.Error))
            {
                metadataError = string.IsNullOrWhiteSpace(metadataError)
                    ? walk.Error
                    : $"{metadataError}; {walk.Error}";
            }
        }
        else if (nodeKind == AuditNodeKind.ReparsePoint)
        {
            totalSizeBytes = 0;
        }
        else if (rootMeta?.Exists == true)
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
            CreatedAtUtc = rootMeta?.CreatedAtUtc,
            LastWriteAtUtc = rootMeta?.LastWriteAtUtc ?? item.RFileLastWriteUtc,
            LastAccessAtUtc = rootMeta?.LastAccessAtUtc,
            DeletedAtUtc = item.DeletedAtUtc,
            Attributes = rootMeta?.Attributes?.ToString(),
            Extension = nodeKind == AuditNodeKind.File
                ? (!string.IsNullOrEmpty(item.Extension) ? item.Extension : Path.GetExtension(leafName).ToLowerInvariant())
                : null,
            HardLinkCount = rootMeta?.HardLinkCount,
            NativeIdentity = rootMeta?.NativeIdentity,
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

    private sealed record DirectoryWalkResult(
        List<AuditTreeNode> Children,
        long TotalBytes,
        int FileCount,
        int DirectoryCount,
        int ReparsePointCount,
        string? Error);

    private static DirectoryWalkResult CaptureDirectoryChildren(
        string directoryPath,
        INativeFileMetadataProvider metadataProvider)
    {
        var longDir = PathSafety.ToLongPath(directoryPath);
        IEnumerable<string> rawEntries;
        try
        {
            rawEntries = Directory.EnumerateFileSystemEntries(longDir);
        }
        catch (Exception ex)
        {
            return new DirectoryWalkResult([], 0, 0, 0, 0, ex.Message);
        }

        var children = new List<AuditTreeNode>();
        long totalBytes = 0;
        int fileCount = 0;
        int dirCount = 0;
        int reparseCount = 0;

        foreach (var rawEntry in rawEntries)
        {
            var cleanEntry = PathSafety.StripLongPathPrefix(rawEntry);
            var childName = Path.GetFileName(cleanEntry);
            if (string.IsNullOrEmpty(childName))
                continue;

            var meta = metadataProvider.CollectMetadata(cleanEntry);

            if (meta.IsReparsePoint)
            {
                // Strictly do NOT traverse into reparse points / symlinks / junctions
                reparseCount++;
                children.Add(new AuditTreeNode
                {
                    Name = childName,
                    NodeKind = AuditNodeKind.ReparsePoint,
                    IsReparsePoint = true,
                    SizeBytes = 0,
                    CreatedAtUtc = meta.CreatedAtUtc,
                    LastWriteAtUtc = meta.LastWriteAtUtc,
                    LastAccessAtUtc = meta.LastAccessAtUtc,
                    Attributes = meta.Attributes?.ToString(),
                    HardLinkCount = meta.HardLinkCount,
                    NativeIdentity = meta.NativeIdentity,
                    MetadataError = meta.Error
                });
                continue;
            }

            if (meta.IsDirectory)
            {
                var sub = CaptureDirectoryChildren(cleanEntry, metadataProvider);
                dirCount += 1 + sub.DirectoryCount;
                fileCount += sub.FileCount;
                reparseCount += sub.ReparsePointCount;
                totalBytes += sub.TotalBytes;

                var err = CombineErrors(meta.Error, sub.Error);
                children.Add(new AuditTreeNode
                {
                    Name = childName,
                    NodeKind = AuditNodeKind.Directory,
                    SizeBytes = sub.TotalBytes,
                    DescendantFileCount = sub.FileCount,
                    DescendantDirectoryCount = sub.DirectoryCount,
                    DescendantReparsePointCount = sub.ReparsePointCount,
                    CreatedAtUtc = meta.CreatedAtUtc,
                    LastWriteAtUtc = meta.LastWriteAtUtc,
                    LastAccessAtUtc = meta.LastAccessAtUtc,
                    Attributes = meta.Attributes?.ToString(),
                    HardLinkCount = meta.HardLinkCount,
                    NativeIdentity = meta.NativeIdentity,
                    MetadataError = err,
                    Children = sub.Children.Count > 0 ? sub.Children : null
                });
            }
            else
            {
                fileCount++;
                totalBytes += meta.SizeBytes;
                var ext = Path.GetExtension(childName).ToLowerInvariant();
                children.Add(new AuditTreeNode
                {
                    Name = childName,
                    NodeKind = AuditNodeKind.File,
                    SizeBytes = meta.SizeBytes,
                    CreatedAtUtc = meta.CreatedAtUtc,
                    LastWriteAtUtc = meta.LastWriteAtUtc,
                    LastAccessAtUtc = meta.LastAccessAtUtc,
                    Attributes = meta.Attributes?.ToString(),
                    Extension = string.IsNullOrEmpty(ext) ? null : ext,
                    HardLinkCount = meta.HardLinkCount,
                    NativeIdentity = meta.NativeIdentity,
                    MetadataError = meta.Error
                });
            }
        }

        children.Sort(CompareTreeNodes);
        return new DirectoryWalkResult(children, totalBytes, fileCount, dirCount, reparseCount, null);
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
        var mergedName = node.Segment;
        var current = node;

        while (!current.IsVirtualPrefix &&
               current.TargetChildren.Count == 0 &&
               current.PrefixChildren.Count == 1)
        {
            var onlyChild = current.PrefixChildren.Values.First();
            if (onlyChild.IsVirtualPrefix)
                break;

            mergedName = JoinPathSegment(mergedName, onlyChild.Segment);
            current = onlyChild;
        }

        var children = new List<AuditTreeNode>(current.PrefixChildren.Count + current.TargetChildren.Count);
        foreach (var prefixChild in current.PrefixChildren.Values)
        {
            children.Add(CompressPrefixNode(prefixChild));
        }

        children.AddRange(current.TargetChildren);
        children.Sort(CompareTreeNodes);

        long aggregateSize = 0;
        foreach (var child in children)
        {
            aggregateSize += child.SizeBytes;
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
        cleaned = cleaned.Replace('/', '\\');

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

        void Walk(AuditTreeNode node)
        {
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

            if (node.Children is not null)
            {
                foreach (var child in node.Children)
                    Walk(child);
            }
        }

        foreach (var root in roots)
            Walk(root);

        return (totalNodes, files, dirs, reparse, totalSize);
    }

    public static List<AuditFlattenedRow> FlattenTree(AuditRecordDetail detail)
    {
        var rows = new List<AuditFlattenedRow>();
        var summary = detail.Summary;

        void Walk(AuditTreeNode node, string? parentPath, AuditTreeNode? enclosingTarget)
        {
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

            if (node.Children is not null)
            {
                foreach (var child in node.Children)
                {
                    Walk(child, currentPath, activeTarget);
                }
            }
        }

        foreach (var root in detail.Roots)
        {
            Walk(root, null, null);
        }

        return rows;
    }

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

        var query = keyword.Trim();

        bool Walk(AuditTreeNode node, string? parentPath)
        {
            var fullPath = JoinPathSegment(parentPath, node.Name);
            if (node.NodeKind != AuditNodeKind.Prefix && NodeMatches(node, fullPath, query))
                return true;

            if (node.Children is not null)
            {
                foreach (var child in node.Children)
                {
                    if (Walk(child, fullPath))
                        return true;
                }
            }

            return false;
        }

        foreach (var root in roots)
        {
            if (Walk(root, null))
                return true;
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
