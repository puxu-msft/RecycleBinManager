using System.Text.Json;
using RecycleBinManager.Server.Models;

namespace RecycleBinManager.Server.Services;

public sealed class PresetStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _storagePath;
    private readonly object _lock = new();
    private List<PresetDefinition> _customPresets = [];

    private static readonly IReadOnlyList<PresetDefinition> BuiltInPresets =
    [
        new PresetDefinition
        {
            Id = "builtin-large-100mb",
            Name = "大文件 (> 100 MB)",
            Description = "占用空间超过 100 MB 的条目，按体积从大到小排序",
            IsBuiltIn = true,
            Filter = new ItemFilter { MinSizeBytes = 100L * 1024 * 1024 },
            Sort = [new SortCriterion { Field = "size", Direction = "desc" }]
        },
        new PresetDefinition
        {
            Id = "builtin-recent-7d",
            Name = "最近 7 天删除",
            Description = "过去 7 天内删除的所有条目，按删除时间倒序",
            IsBuiltIn = true,
            Filter = new ItemFilter { DeletedWithinDays = 7 },
            Sort = [new SortCriterion { Field = "deletedAt", Direction = "desc" }]
        },
        new PresetDefinition
        {
            Id = "builtin-anomalies",
            Name = "孤立与异常项",
            Description = "仅显示 orphan_i、orphan_r 与 corrupted_i 异常条目",
            IsBuiltIn = true,
            Filter = new ItemFilter { HealthStatuses = ["orphan_i", "orphan_r", "corrupted_i"] },
            Sort =
            [
                new SortCriterion { Field = "healthStatus", Direction = "asc" },
                new SortCriterion { Field = "deletedAt", Direction = "desc" }
            ]
        },
        new PresetDefinition
        {
            Id = "builtin-directories",
            Name = "已删除目录",
            Description = "仅显示被删除的目录条目，按体积降序",
            IsBuiltIn = true,
            Filter = new ItemFilter { EntryTypes = ["directory"] },
            Sort = [new SortCriterion { Field = "size", Direction = "desc" }]
        },
        new PresetDefinition
        {
            Id = "builtin-older-30d",
            Name = "超过 30 天未清理",
            Description = "删除时间超过 30 天的历史条目，按时间从旧到新",
            IsBuiltIn = true,
            Filter = new ItemFilter { DeletedOlderThanDays = 30 },
            Sort = [new SortCriterion { Field = "deletedAt", Direction = "asc" }]
        }
    ];

    public PresetStore(string? storagePath = null)
    {
        _storagePath = storagePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RecycleBinManager",
            "presets.json");

        LoadFromDisk();
    }

    public IReadOnlyList<PresetDefinition> GetAll()
    {
        lock (_lock)
        {
            return BuiltInPresets.Concat(_customPresets).ToList();
        }
    }

    public PresetDefinition Create(SavePresetRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
            throw new ArgumentException("方案名称不能为空。");

        var now = DateTimeOffset.UtcNow;
        var preset = new PresetDefinition
        {
            Id = "custom-" + Guid.NewGuid().ToString("N")[..12],
            Name = request.Name.Trim(),
            Description = request.Description?.Trim(),
            IsBuiltIn = false,
            Filter = request.Filter,
            Sort = request.Sort,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };

        lock (_lock)
        {
            _customPresets.Add(preset);
            SaveToDisk();
        }

        return preset;
    }

    public PresetDefinition? Update(string id, SavePresetRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
            throw new ArgumentException("方案名称不能为空。");

        lock (_lock)
        {
            var idx = _customPresets.FindIndex(p => string.Equals(p.Id, id, StringComparison.Ordinal));
            if (idx < 0)
                return null;

            var existing = _customPresets[idx];
            var updated = existing with
            {
                Name = request.Name.Trim(),
                Description = request.Description?.Trim(),
                Filter = request.Filter,
                Sort = request.Sort,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };

            _customPresets[idx] = updated;
            SaveToDisk();
            return updated;
        }
    }

    public bool Delete(string id)
    {
        lock (_lock)
        {
            var removed = _customPresets.RemoveAll(p => string.Equals(p.Id, id, StringComparison.Ordinal));
            if (removed > 0)
            {
                SaveToDisk();
                return true;
            }
            return false;
        }
    }

    private void LoadFromDisk()
    {
        try
        {
            if (!File.Exists(_storagePath))
                return;

            var json = File.ReadAllText(_storagePath);
            var loaded = JsonSerializer.Deserialize<List<PresetDefinition>>(json, JsonOptions);
            if (loaded is not null)
            {
                _customPresets = loaded.Select(p => p with { IsBuiltIn = false }).ToList();
            }
        }
        catch
        {
            _customPresets = [];
        }
    }

    private void SaveToDisk()
    {
        var dir = Path.GetDirectoryName(_storagePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var json = JsonSerializer.Serialize(_customPresets, JsonOptions);
        File.WriteAllText(_storagePath, json);
    }
}
