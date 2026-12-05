using System.Buffers;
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

    public bool TryFindLastMatch(Predicate<T> match, out T result)
    {
        for (int i = _count - 1; i >= 0; i--)
        {
            int idx = (_head + i) % _buffer.Length;
            var candidate = _buffer[idx];
            if (match(candidate))
            {
                result = candidate;
                return true;
            }
        }
        result = default!;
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

    async Task<bool> TryExportJsonToStreamAsync(
        string auditId,
        Func<Stream> openDestination,
        CancellationToken cancellationToken = default)
    {
        var bytes = ExportJson(auditId);
        if (bytes is null) return false;
        var dest = openDestination();
        await dest.WriteAsync(bytes, cancellationToken);
        return true;
    }

    async Task<bool> TryExportCsvToStreamAsync(
        string auditId,
        Func<Stream> openDestination,
        CancellationToken cancellationToken = default)
    {
        var bytes = ExportCsv(auditId);
        if (bytes is null) return false;
        var dest = openDestination();
        await dest.WriteAsync(bytes, cancellationToken);
        return true;
    }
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

        HashSet<AuditOperationType>? opSet = request.OperationTypes is { Count: > 0 }
            ? request.OperationTypes.ToHashSet()
            : null;
        HashSet<AuditRecordStatus>? statusSet = request.Statuses is { Count: > 0 }
            ? request.Statuses.ToHashSet()
            : null;
        string? keyword = string.IsNullOrWhiteSpace(request.Search) ? null : request.Search.Trim();

        // Stream index files and apply all filters inline so non-matching history is never retained in memory.
        var matched = LoadFilteredSummariesFromDisk(
            request.FromUtc,
            request.ToUtc,
            opSet,
            statusSet,
            keyword);

        matched.Sort(static (a, b) =>
        {
            int cmp = b.StartedAtUtc.CompareTo(a.StartedAtUtc);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(b.AuditId, a.AuditId);
        });

        var pageSize = Math.Clamp(request.PageSize <= 0 ? 50 : request.PageSize, 1, 500);
        var totalPages = Math.Max(1, (int)Math.Ceiling(matched.Count / (double)pageSize));
        var page = Math.Clamp(request.Page <= 0 ? 1 : request.Page, 1, totalPages);

        int offset = (page - 1) * pageSize;
        int take = Math.Min(pageSize, Math.Max(0, matched.Count - offset));
        var pageItems = take > 0 ? matched.GetRange(offset, take) : [];

        return new AuditQueryResponse
        {
            Items = pageItems,
            TotalCount = matched.Count,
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

    public async Task<bool> TryExportJsonToStreamAsync(
        string auditId,
        Func<Stream> openDestination,
        CancellationToken cancellationToken = default)
    {
        Flush();
        var detail = LoadDetailFromDisk(auditId);
        if (detail is null)
            return false;

        var dest = openDestination();
        await JsonSerializer.SerializeAsync(dest, detail, PrettyJsonOptions, cancellationToken);
        return true;
    }

    public byte[]? ExportCsv(string auditId)
    {
        Flush();
        var detail = LoadDetailFromDisk(auditId);
        if (detail is null)
            return null;

        int estimatedCapacity = (int)Math.Min((long)Math.Max(1, detail.Summary.TotalNodeCount) * 280 + 1024, 32L * 1024 * 1024);
        using var ms = new MemoryStream(estimatedCapacity);
        AuditTreeBuilder.WriteFlattenedCsvToStream(detail, ms);
        return ms.ToArray();
    }

    public async Task<bool> TryExportCsvToStreamAsync(
        string auditId,
        Func<Stream> openDestination,
        CancellationToken cancellationToken = default)
    {
        Flush();
        var detail = LoadDetailFromDisk(auditId);
        if (detail is null)
            return false;

        var dest = openDestination();
        await AuditTreeBuilder.WriteFlattenedCsvToStreamAsync(detail, dest, cancellationToken);
        return true;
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
        long compressedBytes;

        try
        {
            using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 16384))
            {
                using (var gzip = new GZipStream(fs, CompressionLevel.Optimal, leaveOpen: true))
                using (var counting = new CountingWriteStream(gzip))
                {
                    // Stream-serialize directly through GZipStream -> FileStream without buffering huge JSON in memory
                    JsonSerializer.Serialize(counting, detail, CompactJsonOptions);
                    counting.Flush();
                    uncompressedBytes = counting.BytesWritten;
                }

                fs.Flush();
                compressedBytes = fs.Length;
            }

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
            if (!Directory.Exists(_indexDir))
                return;

            var capacity = _recentSummaries.Capacity;
            var files = GetOrderedIndexFilesDescending();
            var collected = new List<AuditRecordSummary>(Math.Min(capacity, 512));
            var seenIds = new HashSet<string>(StringComparer.Ordinal);

            // Read newest months first and stop once the bounded ring buffer capacity is satisfied.
            foreach (var file in files)
            {
                ReadSummariesFromSingleFile(file, seenIds, summary => collected.Add(summary));
                if (collected.Count >= capacity)
                    break;
            }

            if (collected.Count == 0)
                return;

            collected.Sort(static (a, b) =>
            {
                int cmp = a.StartedAtUtc.CompareTo(b.StartedAtUtc);
                return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.AuditId, b.AuditId);
            });

            int start = Math.Max(0, collected.Count - capacity);
            lock (_bufferLock)
            {
                for (int i = start; i < collected.Count; i++)
                {
                    _recentSummaries.PushOverwriteOldest(collected[i]);
                }
            }
        }
        catch
        {
            // Ignore unreadable index on startup
        }
    }

    private List<string> GetOrderedIndexFilesDescending()
    {
        var files = new List<string>();
        foreach (var file in Directory.EnumerateFiles(_indexDir, "*.jsonl"))
        {
            files.Add(file);
        }
        files.Sort(static (a, b) =>
            StringComparer.Ordinal.Compare(Path.GetFileNameWithoutExtension(b), Path.GetFileNameWithoutExtension(a)));
        return files;
    }

    private static void ReadSummariesFromSingleFile(
        string filePath,
        HashSet<string> seenIds,
        Action<AuditRecordSummary> onSummary)
    {
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 16384);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            while (sr.ReadLine() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    var summary = JsonSerializer.Deserialize<AuditRecordSummary>(line, CompactJsonOptions);
                    if (summary is not null && seenIds.Add(summary.AuditId))
                    {
                        onSummary(summary);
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

    private List<AuditRecordSummary> LoadFilteredSummariesFromDisk(
        DateTimeOffset? fromUtc,
        DateTimeOffset? toUtc,
        HashSet<AuditOperationType>? opSet,
        HashSet<AuditRecordStatus>? statusSet,
        string? keyword)
    {
        if (!Directory.Exists(_indexDir))
            return [];

        string? fromMonth = fromUtc?.ToUniversalTime().ToString("yyyy-MM", CultureInfo.InvariantCulture);
        string? toMonth = toUtc?.ToUniversalTime().ToString("yyyy-MM", CultureInfo.InvariantCulture);

        var files = GetOrderedIndexFilesDescending();
        var results = new List<AuditRecordSummary>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var file in files)
        {
            var monthName = Path.GetFileNameWithoutExtension(file);
            if (fromMonth is not null && string.CompareOrdinal(monthName, fromMonth) < 0)
                continue;
            if (toMonth is not null && string.CompareOrdinal(monthName, toMonth) > 0)
                continue;

            ReadSummariesFromSingleFile(file, seenIds, summary =>
            {
                if (opSet is not null && !opSet.Contains(summary.OperationType))
                    return;
                if (statusSet is not null && !statusSet.Contains(summary.Status))
                    return;
                if (fromUtc.HasValue && summary.StartedAtUtc < fromUtc.Value)
                    return;
                if (toUtc.HasValue && summary.StartedAtUtc > toUtc.Value)
                    return;
                if (keyword is not null &&
                    !SummaryMatchesKeyword(summary, keyword) &&
                    !DetailTreeMatchesKeyword(summary, keyword))
                    return;

                results.Add(summary);
            });
        }

        return results;
    }

    private AuditRecordSummary? FindSummaryById(string auditId)
    {
        lock (_bufferLock)
        {
            if (_recentSummaries.TryFindLastMatch(
                s => string.Equals(s.AuditId, auditId, StringComparison.Ordinal),
                out var cached))
            {
                return cached;
            }
        }

        if (!Directory.Exists(_indexDir))
            return null;

        // Fast path: AuditId begins with yyyyMMdd..., so probe its exact monthly index file first.
        string? primaryMonthFile = null;
        if (TryExtractMonthKeyFromAuditId(auditId, out var monthKey))
        {
            primaryMonthFile = Path.Combine(_indexDir, $"{monthKey}.jsonl");
            if (File.Exists(primaryMonthFile))
            {
                var found = FindSummaryInSingleFile(primaryMonthFile, auditId);
                if (found is not null)
                    return found;
            }
        }

        // Fallback: scan remaining index files newest-first, stopping immediately on first match.
        foreach (var file in GetOrderedIndexFilesDescending())
        {
            if (primaryMonthFile is not null && string.Equals(file, primaryMonthFile, StringComparison.OrdinalIgnoreCase))
                continue;

            var found = FindSummaryInSingleFile(file, auditId);
            if (found is not null)
                return found;
        }

        return null;
    }

    private static AuditRecordSummary? FindSummaryInSingleFile(string filePath, string auditId)
    {
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 16384);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            while (sr.ReadLine() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line) || !line.Contains(auditId, StringComparison.Ordinal))
                    continue;

                try
                {
                    var summary = JsonSerializer.Deserialize<AuditRecordSummary>(line, CompactJsonOptions);
                    if (summary is not null && string.Equals(summary.AuditId, auditId, StringComparison.Ordinal))
                        return summary;
                }
                catch
                {
                    // Skip corrupted line
                }
            }
        }
        catch
        {
            // Ignore transient file read error
        }

        return null;
    }

    private static bool TryExtractMonthKeyFromAuditId(string auditId, out string monthKey)
    {
        if (auditId.Length >= 6 &&
            int.TryParse(auditId.AsSpan(0, 4), out var year) &&
            int.TryParse(auditId.AsSpan(4, 2), out var month) &&
            month is >= 1 and <= 12)
        {
            monthKey = $"{year:D4}-{month:D2}";
            return true;
        }
        monthKey = string.Empty;
        return false;
    }

    private string? ResolveDetailPathForSummary(AuditRecordSummary? summary, string auditId)
    {
        if (!string.IsNullOrWhiteSpace(summary?.DetailFile))
        {
            return ResolveSafeDetailPath(summary.DetailFile);
        }

        if (TryExtractMonthKeyFromAuditId(auditId, out var monthKey))
        {
            return ResolveSafeDetailPath($"details/{monthKey}/{auditId}.tree.json.gz");
        }

        return null;
    }

    private AuditRecordDetail? LoadDetailFromDisk(string auditId)
    {
        if (!IsValidAuditId(auditId))
            return null;

        var summary = FindSummaryById(auditId);
        var detailPath = ResolveDetailPathForSummary(summary, auditId);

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
            using var fs = new FileStream(detailPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 32768);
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

        var detailPath = ResolveDetailPathForSummary(s, s.AuditId);
        if (detailPath is null || !File.Exists(detailPath))
            return false;

        return StreamTreeContainsKeyword(detailPath, keyword);
    }

    private struct StreamSearchNodeFrame
    {
        public int ParentPathLen;
        public int FullPathLen;
        public bool HasPath;
        public bool NodeKindSeen;
        public bool IsPrefix;
        public bool FieldMatched;
    }

    private enum ActiveNodeProperty : byte
    {
        None,
        Name,
        NodeKind,
        SearchableString,
        NativeIdentity,
        Children
    }

    /// <summary>
    /// Forward-streams a GZip-compressed audit detail tree with Utf8JsonReader using O(depth) memory
    /// and pooled byte/char buffers, avoiding AuditRecordDetail deserialization and per-node string allocations.
    /// </summary>
    private static bool StreamTreeContainsKeyword(string gzipDetailPath, string keyword)
    {
        const int InitialBufferSize = 32768;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(InitialBufferSize);
        char[] pathBuf = ArrayPool<char>.Shared.Rent(2048);
        char[] scratchBuf = ArrayPool<char>.Shared.Rent(1024);

        try
        {
            using var fs = new FileStream(gzipDetailPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 16384);
            using var gzip = new GZipStream(fs, CompressionMode.Decompress);

            int bytesInBuffer = ReadMore(gzip, buffer, 0);
            bool isFinalBlock = bytesInBuffer == 0;
            var readerState = new JsonReaderState();

            int topDepth = 0;
            bool expectingRootsArray = false;
            bool inRoots = false;
            bool inNativeIdentity = false;
            bool inNativeIdentitySearchableProp = false;
            int unknownNestedDepth = 0;
            ActiveNodeProperty activeProp = ActiveNodeProperty.None;

            var nodeStack = new List<StreamSearchNodeFrame>(16);

            while (true)
            {
                bool found = ProcessChunk(
                    buffer.AsSpan(0, bytesInBuffer),
                    isFinalBlock,
                    ref readerState,
                    keyword.AsSpan(),
                    ref pathBuf,
                    ref scratchBuf,
                    ref topDepth,
                    ref expectingRootsArray,
                    ref inRoots,
                    ref inNativeIdentity,
                    ref inNativeIdentitySearchableProp,
                    ref unknownNestedDepth,
                    ref activeProp,
                    nodeStack,
                    out int consumed,
                    out bool finishedRoots);

                if (found)
                    return true;
                if (finishedRoots || isFinalBlock)
                    return false;

                int leftover = bytesInBuffer - consumed;
                if (leftover > 0)
                {
                    Buffer.BlockCopy(buffer, consumed, buffer, 0, leftover);
                }

                if (leftover == buffer.Length)
                {
                    var bigger = ArrayPool<byte>.Shared.Rent(buffer.Length * 2);
                    Buffer.BlockCopy(buffer, 0, bigger, 0, leftover);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = bigger;
                }

                int read = ReadMore(gzip, buffer, leftover);
                bytesInBuffer = leftover + read;
                isFinalBlock = read == 0;
            }
        }
        catch
        {
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            ArrayPool<char>.Shared.Return(pathBuf);
            ArrayPool<char>.Shared.Return(scratchBuf);
        }
    }

    private static int ReadMore(Stream stream, byte[] buffer, int offset)
    {
        int totalRead = 0;
        while (offset + totalRead < buffer.Length)
        {
            int n = stream.Read(buffer, offset + totalRead, buffer.Length - offset - totalRead);
            if (n == 0) break;
            totalRead += n;
        }
        return totalRead;
    }

    private static ReadOnlySpan<char> CopyReaderStringToScratch(ref Utf8JsonReader reader, ref char[] scratchBuf)
    {
        int rawLen = reader.HasValueSequence ? (int)reader.ValueSequence.Length : reader.ValueSpan.Length;
        if (rawLen == 0) return ReadOnlySpan<char>.Empty;

        if (scratchBuf.Length < rawLen)
        {
            ArrayPool<char>.Shared.Return(scratchBuf);
            scratchBuf = ArrayPool<char>.Shared.Rent(rawLen);
        }

        int written = reader.CopyString(scratchBuf);
        return scratchBuf.AsSpan(0, written);
    }

    private static void EnsureCharCapacity(ref char[] buffer, int required, int preserveLen)
    {
        if (buffer.Length >= required) return;
        var bigger = ArrayPool<char>.Shared.Rent(Math.Max(required, buffer.Length * 2));
        if (preserveLen > 0)
            Array.Copy(buffer, 0, bigger, 0, preserveLen);
        ArrayPool<char>.Shared.Return(buffer);
        buffer = bigger;
    }

    private static bool ProcessChunk(
        ReadOnlySpan<byte> span,
        bool isFinalBlock,
        ref JsonReaderState state,
        ReadOnlySpan<char> keyword,
        ref char[] pathBuf,
        ref char[] scratchBuf,
        ref int topDepth,
        ref bool expectingRootsArray,
        ref bool inRoots,
        ref bool inNativeIdentity,
        ref bool inNativeIdentitySearchableProp,
        ref int unknownNestedDepth,
        ref ActiveNodeProperty activeProp,
        List<StreamSearchNodeFrame> nodeStack,
        out int bytesConsumed,
        out bool finishedRoots)
    {
        var reader = new Utf8JsonReader(span, isFinalBlock, state);
        finishedRoots = false;

        while (reader.Read())
        {
            var token = reader.TokenType;

            if (!inRoots)
            {
                if (expectingRootsArray)
                {
                    expectingRootsArray = false;
                    if (token == JsonTokenType.StartArray)
                    {
                        inRoots = true;
                        continue;
                    }
                    if (token == JsonTokenType.Null)
                    {
                        finishedRoots = true;
                        break;
                    }
                }

                if (token == JsonTokenType.StartObject)
                {
                    topDepth++;
                }
                else if (token == JsonTokenType.EndObject)
                {
                    topDepth--;
                }
                else if (token == JsonTokenType.PropertyName && topDepth == 1 && reader.ValueTextEquals("roots"u8))
                {
                    expectingRootsArray = true;
                }
                continue;
            }

            if (unknownNestedDepth > 0)
            {
                if (token is JsonTokenType.StartObject or JsonTokenType.StartArray)
                    unknownNestedDepth++;
                else if (token is JsonTokenType.EndObject or JsonTokenType.EndArray)
                    unknownNestedDepth--;
                continue;
            }

            if (inNativeIdentity)
            {
                if (token == JsonTokenType.EndObject)
                {
                    inNativeIdentity = false;
                    inNativeIdentitySearchableProp = false;
                }
                else if (token == JsonTokenType.PropertyName)
                {
                    inNativeIdentitySearchableProp =
                        reader.ValueTextEquals("fileId"u8) ||
                        reader.ValueTextEquals("volumeSerialNumber"u8);
                }
                else if (token == JsonTokenType.String && inNativeIdentitySearchableProp)
                {
                    var valSpan = CopyReaderStringToScratch(ref reader, ref scratchBuf);
                    if (!valSpan.IsEmpty && valSpan.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                    {
                        bytesConsumed = (int)reader.BytesConsumed;
                        state = reader.CurrentState;
                        return true;
                    }
                    inNativeIdentitySearchableProp = false;
                }
                else if (token is JsonTokenType.StartObject or JsonTokenType.StartArray)
                {
                    unknownNestedDepth = 1;
                }
                continue;
            }

            switch (token)
            {
                case JsonTokenType.StartObject:
                    if (activeProp == ActiveNodeProperty.NativeIdentity)
                    {
                        inNativeIdentity = true;
                        activeProp = ActiveNodeProperty.None;
                    }
                    else if (activeProp == ActiveNodeProperty.None)
                    {
                        int parentLen = nodeStack.Count > 0 ? nodeStack[^1].FullPathLen : 0;
                        nodeStack.Add(new StreamSearchNodeFrame { ParentPathLen = parentLen, FullPathLen = parentLen });
                    }
                    else
                    {
                        unknownNestedDepth = 1;
                        activeProp = ActiveNodeProperty.None;
                    }
                    break;

                case JsonTokenType.EndObject:
                    if (nodeStack.Count > 0)
                    {
                        var finished = nodeStack[^1];
                        nodeStack.RemoveAt(nodeStack.Count - 1);
                        if (!finished.IsPrefix &&
                            (finished.FieldMatched ||
                             (finished.HasPath &&
                              pathBuf.AsSpan(0, finished.FullPathLen).Contains(keyword, StringComparison.OrdinalIgnoreCase))))
                        {
                            bytesConsumed = (int)reader.BytesConsumed;
                            state = reader.CurrentState;
                            return true;
                        }
                    }
                    activeProp = ActiveNodeProperty.None;
                    break;

                case JsonTokenType.StartArray:
                    if (activeProp == ActiveNodeProperty.Children)
                    {
                        if (nodeStack.Count > 0)
                        {
                            var parentFrame = nodeStack[^1];
                            if (!parentFrame.IsPrefix &&
                                (parentFrame.FieldMatched ||
                                 (parentFrame.NodeKindSeen &&
                                  parentFrame.HasPath &&
                                  pathBuf.AsSpan(0, parentFrame.FullPathLen).Contains(keyword, StringComparison.OrdinalIgnoreCase))))
                            {
                                bytesConsumed = (int)reader.BytesConsumed;
                                state = reader.CurrentState;
                                return true;
                            }
                        }
                        activeProp = ActiveNodeProperty.None;
                    }
                    else
                    {
                        unknownNestedDepth = 1;
                        activeProp = ActiveNodeProperty.None;
                    }
                    break;

                case JsonTokenType.EndArray:
                    if (nodeStack.Count == 0)
                    {
                        finishedRoots = true;
                        bytesConsumed = (int)reader.BytesConsumed;
                        state = reader.CurrentState;
                        return false;
                    }
                    activeProp = ActiveNodeProperty.None;
                    break;

                case JsonTokenType.PropertyName:
                    if (reader.ValueTextEquals("name"u8))
                        activeProp = ActiveNodeProperty.Name;
                    else if (reader.ValueTextEquals("nodeKind"u8))
                        activeProp = ActiveNodeProperty.NodeKind;
                    else if (reader.ValueTextEquals("children"u8))
                        activeProp = ActiveNodeProperty.Children;
                    else if (reader.ValueTextEquals("nativeIdentity"u8))
                        activeProp = ActiveNodeProperty.NativeIdentity;
                    else if (reader.ValueTextEquals("recycleKey"u8) ||
                             reader.ValueTextEquals("itemId"u8) ||
                             reader.ValueTextEquals("accountName"u8) ||
                             reader.ValueTextEquals("sid"u8) ||
                             reader.ValueTextEquals("outputPath"u8) ||
                             reader.ValueTextEquals("resultMessage"u8))
                        activeProp = ActiveNodeProperty.SearchableString;
                    else
                        activeProp = ActiveNodeProperty.None;
                    break;

                case JsonTokenType.String:
                    if (nodeStack.Count > 0 && activeProp != ActiveNodeProperty.None)
                    {
                        var frame = nodeStack[^1];
                        if (activeProp == ActiveNodeProperty.Name)
                        {
                            var nameSpan = CopyReaderStringToScratch(ref reader, ref scratchBuf);
                            int pLen = frame.ParentPathLen;
                            bool needSep = pLen > 0 && !nameSpan.IsEmpty && pathBuf[pLen - 1] != '\\';
                            int newLen = pLen + (needSep ? 1 : 0) + nameSpan.Length;
                            EnsureCharCapacity(ref pathBuf, newLen, pLen);

                            int writePos = pLen;
                            if (needSep) pathBuf[writePos++] = '\\';
                            nameSpan.CopyTo(pathBuf.AsSpan(writePos));
                            frame.FullPathLen = newLen;
                            frame.HasPath = newLen > 0;

                            if (frame.NodeKindSeen && !frame.IsPrefix &&
                                pathBuf.AsSpan(0, newLen).Contains(keyword, StringComparison.OrdinalIgnoreCase))
                            {
                                bytesConsumed = (int)reader.BytesConsumed;
                                state = reader.CurrentState;
                                return true;
                            }
                        }
                        else if (activeProp == ActiveNodeProperty.NodeKind)
                        {
                            frame.NodeKindSeen = true;
                            frame.IsPrefix = reader.ValueTextEquals("prefix"u8);
                            if (!frame.IsPrefix &&
                                (frame.FieldMatched ||
                                 (frame.HasPath &&
                                  pathBuf.AsSpan(0, frame.FullPathLen).Contains(keyword, StringComparison.OrdinalIgnoreCase))))
                            {
                                bytesConsumed = (int)reader.BytesConsumed;
                                state = reader.CurrentState;
                                return true;
                            }
                        }
                        else if (activeProp == ActiveNodeProperty.SearchableString)
                        {
                            var valSpan = CopyReaderStringToScratch(ref reader, ref scratchBuf);
                            if (!valSpan.IsEmpty && valSpan.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                            {
                                frame.FieldMatched = true;
                                if (frame.NodeKindSeen && !frame.IsPrefix)
                                {
                                    bytesConsumed = (int)reader.BytesConsumed;
                                    state = reader.CurrentState;
                                    return true;
                                }
                            }
                        }
                        nodeStack[^1] = frame;
                    }
                    activeProp = ActiveNodeProperty.None;
                    break;

                default:
                    activeProp = ActiveNodeProperty.None;
                    break;
            }
        }

        bytesConsumed = (int)reader.BytesConsumed;
        state = reader.CurrentState;
        return false;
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
