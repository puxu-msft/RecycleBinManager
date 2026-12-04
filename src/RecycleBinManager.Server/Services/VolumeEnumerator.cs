using RecycleBinManager.Server.Models;

namespace RecycleBinManager.Server.Services;

public sealed record VolumeDescriptor
{
    public required string RootPath { get; init; }
    public string VolumeLabel { get; init; } = "";
    public string DriveType { get; init; } = "";
    public string FileSystem { get; init; } = "";
    public long TotalSizeBytes { get; init; }
    public long AvailableFreeSpaceBytes { get; init; }
    public bool IsReady { get; init; }
}

public interface IVolumeEnumerator
{
    IReadOnlyList<VolumeDescriptor> EnumerateVolumes();
}

public sealed class WindowsVolumeEnumerator : IVolumeEnumerator
{
    public IReadOnlyList<VolumeDescriptor> EnumerateVolumes()
    {
        var result = new List<VolumeDescriptor>();

        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                var isReady = drive.IsReady;
                result.Add(new VolumeDescriptor
                {
                    RootPath = PathSafety.NormalizeRootPath(drive.Name),
                    VolumeLabel = isReady ? SafeGet(() => drive.VolumeLabel, "") : "",
                    DriveType = drive.DriveType.ToString(),
                    FileSystem = isReady ? SafeGet(() => drive.DriveFormat, "") : "",
                    TotalSizeBytes = isReady ? SafeGet(() => drive.TotalSize, 0L) : 0L,
                    AvailableFreeSpaceBytes = isReady ? SafeGet(() => drive.AvailableFreeSpace, 0L) : 0L,
                    IsReady = isReady
                });
            }
            catch
            {
                result.Add(new VolumeDescriptor
                {
                    RootPath = PathSafety.NormalizeRootPath(drive.Name),
                    DriveType = drive.DriveType.ToString(),
                    IsReady = false
                });
            }
        }

        return result;
    }

    private static T SafeGet<T>(Func<T> getter, T fallback)
    {
        try
        {
            return getter();
        }
        catch
        {
            return fallback;
        }
    }
}
