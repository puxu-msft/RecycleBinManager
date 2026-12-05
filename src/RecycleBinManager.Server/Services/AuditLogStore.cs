using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using RecycleBinManager.Server.Models;

namespace RecycleBinManager.Server.Services;

public sealed record AuditStoreOptions
{
    public string? RootDirectory { get; init; }
    public int RecentRingBufferCapacity { get; init; } = 512;
    public int PendingRingBufferCapacity { get; init; } = 128;
    public int LargeTreeNodeThreshold { get; init; } = 2000;
    public int AutoFlushIntervalMs { get; init; } = 1500;
}

/// <summary>
/// Fixed-capacity ring buffer with O(1) push and bounded memory footprint.
/// </summary>
internal sealed class BoundedRingBuffer<T>
{
    private readonly T[] _buffer;
    private int _head;
    private int _count;

    public BoundedRingBuffer(int capacity)
    {
        if (capacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(capacity), "Ring buffer capacity must be positive.");
        _buffer = new T[capacity];
    }

    public int Capacity => _buffer.Length;
    public int Count => _count;
    public bool IsFull => _count == _buffer.Length;

    public void PushOverwriteOldest(T item)
    {
        int writeIdx = (_head + _count) % _buffer.Length;
        _buffer[writeIdx] = item;
        if (_count == _buffer.Length)
        {
            _head = (_head + 1) % _buffer.Length;
        }
        else
        {
            _count++;
        }
    }

    public bool TryEnqueue(T item)
    {
        if (_count == _buffer.Length)
            return false;

        int writeIdx = (_head + _count) % _buffer.Length;
        _buffer[writeIdx] = item;
        _count++;
        return true;
    }

    public List<T> DrainAll()
    {
        if (_count == 0)
            return [];

        var result = new List<T>(_count);
        for (int i = 0; i < _count; i++)
        {
            int idx = (_head + i) % _buffer.Length;
            result.Add(_buffer[idx]);
            _buffer[idx] = default!;
        }
        _head = 0;
        _count = 0;
        return result;
    }

    public List<T> SnapshotNewestFirst()
    {
        if (_count == 0)
            return [];

        var result = new List<T>(_count);
        for (int i = _count - 1; i >= 0; i--)
        {
            int idx = (_head + i) % _buffer.Length;
            result.Add(_buffer[idx]);
        }
        return result;
    }

    public bool TryReplaceLastMatch(Predicate<T> match, Func<T, T> updater)
    {
        for (int i = _count - 1; i >= 0; i--)
        {
            int idx = (_head + i) % _buffer.Length;
            if (match(_buffer[idx]))
            {
                _buffer[idx] = updater(_buffer[idx]);
                return true;
            }
        }
        return false;
    }
}

public interface IAuditLogStore : IDisposable
{
    string StorageDirectory { get; }
    int RecentRingBufferCapacity { get; }
    int RecentRingBufferCount { get; }
    int PendingCount { get; }

    AuditRecordSummary Record(AuditRecordDetail detail, bool flushImmediately = false);

    AuditRecordSummary RecordElevation(
        string actorUser,
        bool isAdministrator,
        string instanceId,
        bool isSupervised,
        bool accepted,
        int statusCode,
        string message);

    void Flush();
    AuditQueryResponse Query(AuditQueryRequest request);
    AuditRecordDetailResponse? GetDetail(string auditId, string? search = null);
    byte[]? ExportJson(string auditId);
    byte[]? ExportCsv(string auditId);
}

public sealed class AuditLogStore : IAuditLogStore
{
    private static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly JsonSerializerOptions PrettyJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private sealed class PendingWriteItem
    {
        public required AuditRecordSummary Summary { get; set; }
        public AuditRecordDetail? DetailToPersist { get; set; }
    }

    private readonly string _rootDir;
    private readonly string _indexDir;
    private readonly string _detailsDir;
    private readonly int _largeTreeNodeThreshold;

    private readonly object _bufferLock = new();
    private readonly object _diskWriteLock = new();
    private readonly BoundedRingBuffer<AuditRecordSummary> _recentSummaries;
    private readonly BoundedRingBuffer<PendingWriteItem> _pendingQueue;
    private readonly Timer? _flushTimer;
    private bool _disposed;

    public string StorageDirectory => _rootDir;
    public int RecentRingBufferCapacity => _recentSummaries.Capacity;
    public int RecentRingBufferCount
    {
        get
        {
            lock (_bufferLock) return _recentSummaries.Count;
        }
    }

    public int PendingCount
    {
        get
        {
            lock (_bufferLock) return _pendingQueue.Count;
        }
    }

    public AuditLogStore(AuditStoreOptions? options = null)
    {
        var opts = options ?? new AuditStoreOptions();
        _rootDir = string.IsNullOrWhiteSpace(opts.RootDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "RecycleBinManager",
                "audit")
            : Path.GetFullPath(opts.RootDirectory);

        _indexDir = Path.Combine(_rootDir, "index");
        _detailsDir = Path.Combine(_rootDir, "details");
        _largeTreeNodeThreshold = Math.Max(1, opts.LargeTreeNodeThreshold);

        _recentSummaries = new BoundedRingBuffer<AuditRecordSummary>(Math.Max(1, opts.RecentRingBufferCapacity));
        _pendingQueue = new BoundedRingBuffer<PendingWriteItem>(Math.Max(1, opts.PendingRingBufferCapacity));

        PreloadRecentSummaries();

        if (opts.AutoFlushIntervalMs > 0)
        {
            _flushTimer = new Timer(_ =>
            {
                try
                {
                    Flush();
                }
                catch
                {
                    // Background flush errors are retried on next explicit Flush()
                }
            }, null, opts.AutoFlushIntervalMs, opts.AutoFlushIntervalMs);
        }
    }

    public static string GenerateAuditId(DateTimeOffset utcNow)
    {
        return $"{utcNow:yyyyMMddHHmmssfff}_{Guid.NewGuid().ToString("N")[..8]}";
    }

    public AuditRecordSummary Record(AuditRecordDetail detail, bool flushImmediately = false)
    {
        var summary = detail.Summary;
        var monthKey = summary.StartedAtUtc.ToUniversalTime().ToString("yyyy-MM", CultureInfo.InvariantCulture);
        var relDetailPath = $"details/{monthKey}/{summary.AuditId}.tree.json.gz";

        summary = summary with
        {
            SchemaVersion = AuditPolicies.CurrentSchemaVersion,
            MetadataPolicy = AuditPolicies.MetadataOnlyNoContentRead,
            DetailFile = relDetailPath
        };

        var normalizedDetail = detail with { Summary = summary };

        // For large directory trees (or immediate-flush records), stream-compress directly to disk
        // so large expanded object trees are NEVER held in the bounded in-memory ring buffer.
        bool streamDirectToDisk = flushImmediately || summary.TotalNodeCount >= _largeTreeNodeThreshold;

        PendingWriteItem pendingItem;
        if (streamDirectToDisk)
        {
            var (uncompressed, compressed) = PersistDetailTreeGzip(normalizedDetail, relDetailPath);
            summary = summary with
            {
                UncompressedBytes = uncompressed,
                CompressedBytes = compressed
            };
            pendingItem = new PendingWriteItem
            {
                Summary = summary,
                DetailToPersist = null // Already written & freed from memory
            };
        }
        else
        {
            pendingItem = new PendingWriteItem
            {
                Summary = summary,
                DetailToPersist = normalizedDetail
            };
        }

        if (flushImmediately)
        {
            lock (_diskWriteLock)
            {
                List<PendingWriteItem> batch;
                lock (_bufferLock)
                {
                    _recentSummaries.PushOverwriteOldest(summary);
                    batch = _pendingQueue.DrainAll();
                    batch.Add(pendingItem);
                }

                PersistPendingBatchLocked(batch);
            }
            return summary;
        }

        // Fast path: push into bounded in-memory ring buffer without acquiring disk lock
        bool needsBackpressureFlush = false;
        lock (_bufferLock)
        {
            _recentSummaries.PushOverwriteOldest(summary);
            if (!_pendingQueue.TryEnqueue(pendingItem))
            {
                needsBackpressureFlush = true;
            }
        }

        if (needsBackpressureFlush)
        {
            // Strict lock order (_diskWriteLock -> _bufferLock) ensures Flush() is linearizable and deadlock-free
            lock (_diskWriteLock)
            {
                List<PendingWriteItem> overflowBatch;
                lock (_bufferLock)
                {
                    if (_pendingQueue.TryEnqueue(pendingItem))
                    {
                        return summary;
                    }

                    overflowBatch = _pendingQueue.DrainAll();
                    _pendingQueue.TryEnqueue(pendingItem);
                }

                if (overflowBatch.Count > 0)
                {
                    PersistPendingBatchLocked(overflowBatch);
                }
            }
        }

        return summary;
    }

    public AuditRecordSummary RecordElevation(
        string actorUser,
        bool isAdministrator,
        string instanceId,
        bool isSupervised,
        bool accepted,
        int statusCode,
        string message)
    {
        var now = DateTimeOffset.UtcNow;
        var summary = new AuditRecordSummary
        {
            AuditId = GenerateAuditId(now),
            SchemaVersion = AuditPolicies.CurrentSchemaVersion,
            MetadataPolicy = AuditPolicies.MetadataOnlyNoContentRead,
            OperationType = AuditOperationType.Elevate,
            Status = accepted ? AuditRecordStatus.Accepted : AuditRecordStatus.Rejected,
            StartedAtUtc = now,
            CompletedAtUtc = now,
            DurationMs = 0,
            ActorUser = actorUser,
            IsAdministrator = isAdministrator,
            MachineName = Environment.MachineName,
            InstanceId = instanceId,
            RequestParameters = new AuditRequestParameters
            {
                IsSupervised = isSupervised,
                Accepted = accepted,
                HttpStatusCode = statusCode,
                Message = message
            },
            RequestedCount = 1,
            SucceededCount = accepted ? 1 : 0,
            SkippedCount = 0,
            FailedCount = accepted ? 0 : 1,
            RequiresElevation = false
        };

        // Elevation restarts the worker process, so flush immediately to guarantee durability before exit
        return Record(new AuditRecordDetail
        {
            Summary = summary,
            Roots = []
        }, flushImmediately: true);
    }

    public void Flush()
    {
        // Always acquire _diskWriteLock before _bufferLock so any concurrent backpressure flush
        // finishes persisting to disk before Flush() returns.
        lock (_diskWriteLock)
        {
            List<PendingWriteItem> batch;
            lock (_bufferLock)
            {
                batch = _pendingQueue.DrainAll();
            }

            if (batch.Count > 0)
            {
                PersistPendingBatchLocked(batch);
            }
        }
    }

    public AuditQueryResponse Query(AuditQueryRequest request)
    {
        Flush();

        var allSummaries = LoadSummariesFromDisk(request.FromUtc, request.ToUtc);

        IEnumerable<AuditRecordSummary> filtered = allSummaries;

        if (request.OperationTypes is { Count: > 0 })
        {
            var opSet = request.OperationTypes.ToHashSet();
            filtered = filtered.Where(s => opSet.Contains(s.OperationType));
        }

        if (request.Statuses is { Count: > 0 })
        {
            var statusSet = request.Statuses.ToHashSet();
            filtered = filtered.Where(s => statusSet.Contains(s.Status));
        }

        if (request.FromUtc.HasValue)
        {
            filtered = filtered.Where(s => s.StartedAtUtc >= request.FromUtc.Value);
        }

        if (request.ToUtc.HasValue)
        {
            filtered = filtered.Where(s => s.StartedAtUtc <= request.ToUtc.Value);
        }

        if (!string.IsNullOrWhiteSpace(request.Search))
        {
            var keyword = request.Search.Trim();
            filtered = filtered.Where(s => SummaryMatchesKeyword(s, keyword) || DetailTreeMatchesKeyword(s, keyword));
        }

        var ordered = filtered
            .OrderByDescending(s => s.StartedAtUtc)
            .ThenByDescending(s => s.AuditId, StringComparer.Ordinal)
            .ToList();

        var pageSize = Math.Clamp(request.PageSize <= 0 ? 50 : request.PageSize, 1, 500);
        var totalPages = Math.Max(1, (int)Math.Ceiling(ordered.Count / (double)pageSize));
        var page = Math.Clamp(request.Page <= 0 ? 1 : request.Page, 1, totalPages);

        var pageItems = ordered
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToList();

        return new AuditQueryResponse
        {
            Items = pageItems,
            TotalCount = ordered.Count,
            Page = page,
            PageSize = pageSize,
            TotalPages = totalPages,
            StorageDirectory = _rootDir,
            RecentRingBufferCount = RecentRingBufferCount,
            RecentRingBufferCapacity = RecentRingBufferCapacity
        };
    }

    public AuditRecordDetailResponse? GetDetail(string auditId, string? search = null)
    {
        if (string.IsNullOrWhiteSpace(auditId))
            return null;

        Flush();
        var detail = LoadDetailFromDisk(auditId);
        if (detail is null)
            return null;

        if (string.IsNullOrWhiteSpace(search))
        {
            return new AuditRecordDetailResponse
            {
                Summary = detail.Summary,
                Roots = detail.Roots
            };
        }

        var (filteredRoots, matchedCount) = AuditTreeBuilder.FilterTree(detail.Roots, search);
        return new AuditRecordDetailResponse
        {
            Summary = detail.Summary,
            Roots = filteredRoots,
            AppliedSearch = search.Trim(),
            MatchedNodeCount = matchedCount
        };
    }

    public byte[]? ExportJson(string auditId)
    {
        Flush();
        var detail = LoadDetailFromDisk(auditId);
        if (detail is null)
            return null;

        return JsonSerializer.SerializeToUtf8Bytes(detail, PrettyJsonOptions);
    }

    public byte[]? ExportCsv(string auditId)
    {
        Flush();
        var detail = LoadDetailFromDisk(auditId);
        if (detail is null)
            return null;

        var rows = AuditTreeBuilder.FlattenTree(detail);
        var sb = new StringBuilder();
        sb.AppendLine("审计ID,操作类型,操作时间(UTC),执行用户,管理员权限,节点类型,是否操作目标,完整逻辑路径,名称,大小(字节),$I记录大小(字节),子文件数,子目录数,子重解析点数,创建时间(UTC),修改时间(UTC),访问时间(UTC),回收站删除时间(UTC),文件属性,重解析点,扩展名,硬链接数,原生标识类型,卷序列号,原生FileId,卷,文件系统,用户SID,账户名,$I/$R键,$I版本,健康状态,执行结果,输出路径,结果消息,需提权,元数据错误");

        if (rows.Count == 0)
        {
            // E.g. elevate operation with no file tree nodes: emit single operation-level row with exact 37 columns
            var s = detail.Summary;
            var cols = new string[37];
            cols[0] = CsvEscape(s.AuditId);
            cols[1] = CsvEscape(OpTypeToString(s.OperationType));
            cols[2] = CsvEscape(s.StartedAtUtc.ToString("O", CultureInfo.InvariantCulture));
            cols[3] = CsvEscape(s.ActorUser);
            cols[4] = s.IsAdministrator ? "true" : "false";
            cols[5] = "operation";
            cols[6] = "true";
            cols[9] = "0";
            cols[32] = CsvEscape(StatusToString(s.Status));
            cols[34] = CsvEscape(s.RequestParameters?.Message ?? "");
            cols[35] = s.RequiresElevation ? "true" : "false";
            sb.AppendLine(string.Join(',', cols));
        }
        else
        {
            foreach (var r in rows)
            {
                sb.Append(CsvEscape(r.AuditId)).Append(',');
                sb.Append(CsvEscape(OpTypeToString(r.OperationType))).Append(',');
                sb.Append(CsvEscape(r.StartedAtUtc.ToString("O", CultureInfo.InvariantCulture))).Append(',');
                sb.Append(CsvEscape(r.ActorUser)).Append(',');
                sb.Append(r.IsAdministrator ? "true" : "false").Append(',');
                sb.Append(CsvEscape(NodeKindToString(r.NodeKind))).Append(',');
                sb.Append(r.IsOperationTarget ? "true" : "false").Append(',');
                sb.Append(CsvEscape(r.FullLogicalPath)).Append(',');
                sb.Append(CsvEscape(r.Name)).Append(',');
                sb.Append(r.SizeBytes.ToString(CultureInfo.InvariantCulture)).Append(',');
                sb.Append(r.RecordedSizeBytes?.ToString(CultureInfo.InvariantCulture) ?? "").Append(',');
                sb.Append(r.DescendantFileCount?.ToString(CultureInfo.InvariantCulture) ?? "").Append(',');
                sb.Append(r.DescendantDirectoryCount?.ToString(CultureInfo.InvariantCulture) ?? "").Append(',');
                sb.Append(r.DescendantReparsePointCount?.ToString(CultureInfo.InvariantCulture) ?? "").Append(',');
                sb.Append(CsvEscape(FormatUtc(r.CreatedAtUtc))).Append(',');
                sb.Append(CsvEscape(FormatUtc(r.LastWriteAtUtc))).Append(',');
                sb.Append(CsvEscape(FormatUtc(r.LastAccessAtUtc))).Append(',');
                sb.Append(CsvEscape(FormatUtc(r.DeletedAtUtc))).Append(',');
                sb.Append(CsvEscape(r.Attributes ?? "")).Append(',');
                sb.Append(r.IsReparsePoint ? "true" : "false").Append(',');
                sb.Append(CsvEscape(r.Extension ?? "")).Append(',');
                sb.Append(r.HardLinkCount?.ToString(CultureInfo.InvariantCulture) ?? "").Append(',');
                sb.Append(CsvEscape(r.NativeIdentity?.Kind ?? "")).Append(',');
                sb.Append(CsvEscape(r.NativeIdentity?.VolumeSerialNumber ?? "")).Append(',');
                sb.Append(CsvEscape(r.NativeIdentity?.FileId ?? "")).Append(',');
                sb.Append(CsvEscape(r.VolumeRoot ?? "")).Append(',');
                sb.Append(CsvEscape(r.FileSystem ?? "")).Append(',');
                sb.Append(CsvEscape(r.Sid ?? "")).Append(',');
                sb.Append(CsvEscape(r.AccountName ?? "")).Append(',');
                sb.Append(CsvEscape(r.RecycleKey ?? "")).Append(',');
                sb.Append(r.IFileVersion?.ToString(CultureInfo.InvariantCulture) ?? "").Append(',');
                sb.Append(CsvEscape(r.HealthStatus.HasValue ? HealthToString(r.HealthStatus.Value) : "")).Append(',');
                sb.Append(CsvEscape(r.ResultStatus ?? "")).Append(',');
                sb.Append(CsvEscape(r.OutputPath ?? "")).Append(',');
                sb.Append(CsvEscape(r.ResultMessage ?? "")).Append(',');
                sb.Append(r.RequiresElevation == true ? "true" : (r.RequiresElevation == false ? "false" : "")).Append(',');
                sb.AppendLine(CsvEscape(r.MetadataError ?? ""));
            }
        }

        var bom = Encoding.UTF8.GetPreamble();
        var body = Encoding.UTF8.GetBytes(sb.ToString());
        var result = new byte[bom.Length + body.Length];
        Buffer.BlockCopy(bom, 0, result, 0, bom.Length);
        Buffer.BlockCopy(body, 0, result, bom.Length, body.Length);
        return result;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _flushTimer?.Dispose();
        try
        {
            Flush();
        }
        catch
        {
            // Best-effort flush on dispose
        }
    }

    private void PersistPendingBatchLocked(List<PendingWriteItem> batch)
    {
        Directory.CreateDirectory(_indexDir);
        Directory.CreateDirectory(_detailsDir);

        // Group JSONL appends by monthly index file
        var linesByMonth = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        foreach (var item in batch)
        {
            var summary = item.Summary;
            if (item.DetailToPersist is not null && !string.IsNullOrWhiteSpace(summary.DetailFile))
            {
                var (uncompressed, compressed) = PersistDetailTreeGzip(item.DetailToPersist, summary.DetailFile);
                summary = summary with
                {
                    UncompressedBytes = uncompressed,
                    CompressedBytes = compressed
                };
                item.Summary = summary;
                item.DetailToPersist = null; // Release tree immediately after writing

                lock (_bufferLock)
                {
                    _recentSummaries.TryReplaceLastMatch(
                        s => string.Equals(s.AuditId, summary.AuditId, StringComparison.Ordinal),
                        _ => summary);
                }
            }

            var monthKey = summary.StartedAtUtc.ToUniversalTime().ToString("yyyy-MM", CultureInfo.InvariantCulture);
            if (!linesByMonth.TryGetValue(monthKey, out var lines))
            {
                lines = [];
                linesByMonth[monthKey] = lines;
            }

            lines.Add(JsonSerializer.Serialize(summary, CompactJsonOptions));
        }

        foreach (var (monthKey, lines) in linesByMonth)
        {
            var indexPath = Path.Combine(_indexDir, $"{monthKey}.jsonl");
            using var fs = new FileStream(indexPath, FileMode.Append, FileAccess.Write, FileShare.Read);
            using var sw = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            foreach (var line in lines)
            {
                sw.WriteLine(line);
            }
            sw.Flush();
        }
    }

    private (long UncompressedBytes, long CompressedBytes) PersistDetailTreeGzip(AuditRecordDetail detail, string relDetailPath)
    {
        var fullPath = ResolveSafeDetailPath(relDetailPath);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var tempPath = fullPath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        long uncompressedBytes;

        try
        {
            using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var gzip = new GZipStream(fs, CompressionLevel.Optimal, leaveOpen: true))
            using (var counting = new CountingWriteStream(gzip))
            {
                // Stream-serialize directly through GZipStream -> FileStream without buffering huge JSON in memory
                JsonSerializer.Serialize(counting, detail, CompactJsonOptions);
                counting.Flush();
                uncompressedBytes = counting.BytesWritten;
            }

            var compressedBytes = new FileInfo(tempPath).Length;
            File.Move(tempPath, fullPath, overwrite: true);
            return (uncompressedBytes, compressedBytes);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
            catch { }
            throw;
        }
    }

    private void PreloadRecentSummaries()
    {
        try
        {
            var summaries = LoadSummariesFromDisk(null, null);
            var recent = summaries
                .OrderBy(s => s.StartedAtUtc)
                .ThenBy(s => s.AuditId, StringComparer.Ordinal)
                .TakeLast(_recentSummaries.Capacity);

            lock (_bufferLock)
            {
                foreach (var item in recent)
                {
                    _recentSummaries.PushOverwriteOldest(item);
                }
            }
        }
        catch
        {
            // Ignore unreadable index on startup
        }
    }

    private List<AuditRecordSummary> LoadSummariesFromDisk(DateTimeOffset? fromUtc, DateTimeOffset? toUtc)
    {
        if (!Directory.Exists(_indexDir))
            return [];

        string? fromMonth = fromUtc?.ToUniversalTime().ToString("yyyy-MM", CultureInfo.InvariantCulture);
        string? toMonth = toUtc?.ToUniversalTime().ToString("yyyy-MM", CultureInfo.InvariantCulture);

        var files = Directory.EnumerateFiles(_indexDir, "*.jsonl")
            .OrderByDescending(f => Path.GetFileNameWithoutExtension(f), StringComparer.Ordinal)
            .ToList();

        var results = new List<AuditRecordSummary>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var file in files)
        {
            var monthName = Path.GetFileNameWithoutExtension(file);
            if (fromMonth is not null && string.CompareOrdinal(monthName, fromMonth) < 0)
                continue;
            if (toMonth is not null && string.CompareOrdinal(monthName, toMonth) > 0)
                continue;

            try
            {
                using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var sr = new StreamReader(fs, Encoding.UTF8);
                while (sr.ReadLine() is { } line)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try
                    {
                        var summary = JsonSerializer.Deserialize<AuditRecordSummary>(line, CompactJsonOptions);
                        if (summary is not null && seenIds.Add(summary.AuditId))
                        {
                            results.Add(summary);
                        }
                    }
                    catch
                    {
                        // Skip corrupted line without losing remaining index entries
                    }
                }
            }
            catch
            {
                // Ignore transient read error on a single file
            }
        }

        return results;
    }

    private AuditRecordDetail? LoadDetailFromDisk(string auditId)
    {
        if (!IsValidAuditId(auditId))
            return null;

        AuditRecordSummary? summary = null;
        lock (_bufferLock)
        {
            summary = _recentSummaries.SnapshotNewestFirst()
                .FirstOrDefault(s => string.Equals(s.AuditId, auditId, StringComparison.Ordinal));
        }

        summary ??= LoadSummariesFromDisk(null, null)
            .FirstOrDefault(s => string.Equals(s.AuditId, auditId, StringComparison.Ordinal));

        string? detailPath = null;
        if (!string.IsNullOrWhiteSpace(summary?.DetailFile))
        {
            detailPath = ResolveSafeDetailPath(summary.DetailFile);
        }
        else if (auditId.Length >= 6 &&
                 int.TryParse(auditId[..4], out var year) &&
                 int.TryParse(auditId[4..6], out var month))
        {
            var guessedRel = $"details/{year:D4}-{month:D2}/{auditId}.tree.json.gz";
            detailPath = ResolveSafeDetailPath(guessedRel);
        }

        if (detailPath is null || !File.Exists(detailPath))
        {
            if (summary is not null)
            {
                return new AuditRecordDetail { Summary = summary, Roots = [] };
            }
            return null;
        }

        try
        {
            using var fs = new FileStream(detailPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var gzip = new GZipStream(fs, CompressionMode.Decompress);
            var detail = JsonSerializer.Deserialize<AuditRecordDetail>(gzip, CompactJsonOptions);
            if (detail is null)
                return null;

            // Prefer index summary compression metrics if newer
            if (summary is not null && summary.CompressedBytes > 0 && detail.Summary.CompressedBytes == 0)
            {
                detail = detail with
                {
                    Summary = detail.Summary with
                    {
                        UncompressedBytes = summary.UncompressedBytes,
                        CompressedBytes = summary.CompressedBytes
                    }
                };
            }

            return detail;
        }
        catch
        {
            return summary is not null ? new AuditRecordDetail { Summary = summary, Roots = [] } : null;
        }
    }

    private string ResolveSafeDetailPath(string relativePath)
    {
        var normalized = relativePath.Replace('/', Path.DirectorySeparatorChar);
        var full = Path.GetFullPath(Path.Combine(_rootDir, normalized));
        if (!PathSafety.IsStrictlyUnderDirectory(full, _rootDir))
            throw new RecycleBinSecurityException("审计详情文件路径超出审计存储目录范围。");
        return full;
    }

    private static bool IsValidAuditId(string auditId)
    {
        if (string.IsNullOrWhiteSpace(auditId) || auditId.Length > 64)
            return false;
        foreach (var ch in auditId)
        {
            if (!(char.IsLetterOrDigit(ch) || ch == '_' || ch == '-'))
                return false;
        }
        return true;
    }

    private static bool SummaryMatchesKeyword(AuditRecordSummary s, string keyword)
    {
        if (s.AuditId.Contains(keyword, StringComparison.OrdinalIgnoreCase)) return true;
        if (s.ActorUser.Contains(keyword, StringComparison.OrdinalIgnoreCase)) return true;
        if (OpTypeToString(s.OperationType).Contains(keyword, StringComparison.OrdinalIgnoreCase)) return true;
        if (StatusToString(s.Status).Contains(keyword, StringComparison.OrdinalIgnoreCase)) return true;
        if (!string.IsNullOrEmpty(s.RequestParameters?.TargetDirectory) &&
            s.RequestParameters.TargetDirectory.Contains(keyword, StringComparison.OrdinalIgnoreCase)) return true;
        if (!string.IsNullOrEmpty(s.RequestParameters?.Message) &&
            s.RequestParameters.Message.Contains(keyword, StringComparison.OrdinalIgnoreCase)) return true;
        if (s.Volumes.Any(v => v.Contains(keyword, StringComparison.OrdinalIgnoreCase))) return true;
        if (s.Sids.Any(v => v.Contains(keyword, StringComparison.OrdinalIgnoreCase))) return true;
        if (s.SamplePaths.Any(p => p.Contains(keyword, StringComparison.OrdinalIgnoreCase))) return true;
        return false;
    }

    private bool DetailTreeMatchesKeyword(AuditRecordSummary s, string keyword)
    {
        if (s.TotalNodeCount <= 0)
            return false;

        var detail = LoadDetailFromDisk(s.AuditId);
        return detail is not null && AuditTreeBuilder.TreeContainsKeyword(detail.Roots, keyword);
    }

    private static string FormatUtc(DateTimeOffset? value) =>
        value?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) ?? "";

    private static string CsvEscape(string? val)
    {
        if (string.IsNullOrEmpty(val)) return "";
        if (val.Contains(',') || val.Contains('"') || val.Contains('\n') || val.Contains('\r'))
        {
            return "\"" + val.Replace("\"", "\"\"") + "\"";
        }
        return val;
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

    private sealed class CountingWriteStream : Stream
    {
        private readonly Stream _inner;
        public long BytesWritten { get; private set; }

        public CountingWriteStream(Stream inner) => _inner = inner;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => BytesWritten;
        public override long Position { get => BytesWritten; set => throw new NotSupportedException(); }

        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            _inner.Write(buffer, offset, count);
            BytesWritten += count;
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            _inner.Write(buffer);
            BytesWritten += buffer.Length;
        }
    }
}
