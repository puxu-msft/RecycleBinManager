using System.Text;
using System.Text.Json;
using RecycleBinManager.Server.Models;
using RecycleBinManager.Server.Services;
using Xunit;

namespace RecycleBinManager.Tests;

public class ExportAndPresetTests
{
    [Fact]
    public void ExportCsvAndJson_ContainsUtf8BomEscapedFieldsAndValidJson()
    {
        var items = new List<RecycleItem>
        {
            new()
            {
                Id = "abc123def456",
                VolumeRoot = @"C:\",
                FileSystem = "NTFS",
                Sid = "S-1-5-21-1000-1001",
                AccountName = @"PC\Alice",
                IsSidResolved = true,
                RecycleKey = "KEY1.csv",
                HealthStatus = ItemHealthStatus.Normal,
                EntryType = EntryType.File,
                IFileVersion = 2,
                OriginalName = "report, \"Q1\".csv",
                OriginalPath = @"C:\Data\report, ""Q1"".csv",
                OriginalDirectory = @"C:\Data",
                Extension = ".csv",
                SizeBytes = 4096,
                DeletedAtUtc = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero),
                HasIFile = true,
                IFilePath = @"C:\$Recycle.Bin\S-1-5-21-1000-1001\$IKEY1.csv",
                HasRFile = true,
                RFilePath = @"C:\$Recycle.Bin\S-1-5-21-1000-1001\$RKEY1.csv"
            }
        };

        var csvBytes = ItemQueryEngine.ExportCsv(items);
        // UTF-8 BOM
        Assert.Equal(0xEF, csvBytes[0]);
        Assert.Equal(0xBB, csvBytes[1]);
        Assert.Equal(0xBF, csvBytes[2]);

        var csvText = Encoding.UTF8.GetString(csvBytes, 3, csvBytes.Length - 3);
        Assert.Contains("\"report, \"\"Q1\"\".csv\"", csvText);
        Assert.Contains("4096", csvText);

        var jsonBytes = ItemQueryEngine.ExportJson(items);
        using var doc = JsonDocument.Parse(jsonBytes);
        Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
        Assert.Equal(1, doc.RootElement.GetArrayLength());
        Assert.Equal("abc123def456", doc.RootElement[0].GetProperty("id").GetString());
    }

    [Fact]
    public void PresetStore_PersistsCustomPresetsAndProtectsBuiltIns()
    {
        using var ws = new TempTestWorkspace();
        var presetPath = Path.Combine(ws.RootDir, "presets.json");

        var store = new PresetStore(presetPath);
        var initial = store.GetAll();
        Assert.True(initial.Count >= 5);
        Assert.All(initial, p => Assert.True(p.IsBuiltIn));

        var created = store.Create(new SavePresetRequest
        {
            Name = "大型日志清理",
            Description = "大于 50MB 的 .log 文件",
            Filter = new ItemFilter { IncludeExtensions = [".log"], MinSizeBytes = 50 * 1024 * 1024 },
            Sort = [new SortCriterion { Field = "size", Direction = "desc" }]
        });
        Assert.False(created.IsBuiltIn);

        var updated = store.Update(created.Id, new SavePresetRequest
        {
            Name = "大型日志清理 v2",
            Description = "更新说明",
            Filter = created.Filter,
            Sort = created.Sort
        });
        Assert.NotNull(updated);
        Assert.Equal("大型日志清理 v2", updated!.Name);

        // Reload from disk to confirm persistence
        var reloadedStore = new PresetStore(presetPath);
        Assert.Contains(reloadedStore.GetAll(), p => p.Id == created.Id && p.Name == "大型日志清理 v2");

        // Cannot delete built-in
        Assert.False(reloadedStore.Delete(initial[0].Id));
        // Can delete custom
        Assert.True(reloadedStore.Delete(created.Id));
        Assert.DoesNotContain(reloadedStore.GetAll(), p => p.Id == created.Id);
    }
}
