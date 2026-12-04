using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using RecycleBinManager.Server.Services;

namespace RecycleBinManager.Tests;

public sealed class TempTestWorkspace : IDisposable
{
    public string RootDir { get; }

    public TempTestWorkspace()
    {
        RootDir = Path.Combine(Path.GetTempPath(), "RbmTests_" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(RootDir);
    }

    public string CreateFakeVolume(string name)
    {
        var volRoot = Path.Combine(RootDir, name);
        Directory.CreateDirectory(Path.Combine(volRoot, "$Recycle.Bin"));
        return PathSafety.NormalizeRootPath(volRoot);
    }

    public string EnsureSidBin(string volumeRoot, string sid)
    {
        var sidDir = Path.Combine(volumeRoot, "$Recycle.Bin", sid);
        Directory.CreateDirectory(sidDir);
        return sidDir;
    }

    public static byte[] BuildIFileV1(string originalPath, long originalSize, DateTimeOffset deletedAtUtc)
    {
        var buf = new byte[544];
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(0, 8), 1);
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(8, 8), originalSize);
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(16, 8), deletedAtUtc.ToFileTime());
        var pathBytes = Encoding.Unicode.GetBytes(originalPath + "\0");
        pathBytes.AsSpan(0, Math.Min(pathBytes.Length, 520)).CopyTo(buf.AsSpan(24, 520));
        return buf;
    }

    public static byte[] BuildIFileV2(string originalPath, long originalSize, DateTimeOffset deletedAtUtc)
    {
        var pathWithNull = originalPath + "\0";
        var pathBytes = Encoding.Unicode.GetBytes(pathWithNull);
        var buf = new byte[28 + pathBytes.Length];
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(0, 8), 2);
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(8, 8), originalSize);
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(16, 8), deletedAtUtc.ToFileTime());
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(24, 4), (uint)pathWithNull.Length);
        pathBytes.CopyTo(buf.AsSpan(28));
        return buf;
    }

    public void WriteRecycledFile(
        string volumeRoot,
        string sid,
        string key,
        string originalPath,
        byte[] content,
        DateTimeOffset deletedAtUtc,
        int iVersion = 2)
    {
        var sidDir = EnsureSidBin(volumeRoot, sid);
        var iBytes = iVersion == 1
            ? BuildIFileV1(originalPath, content.LongLength, deletedAtUtc)
            : BuildIFileV2(originalPath, content.LongLength, deletedAtUtc);

        File.WriteAllBytes(Path.Combine(sidDir, "$I" + key), iBytes);
        File.WriteAllBytes(Path.Combine(sidDir, "$R" + key), content);
    }

    public string WriteRecycledDirectory(
        string volumeRoot,
        string sid,
        string key,
        string originalPath,
        long recordedSize,
        DateTimeOffset deletedAtUtc,
        int iVersion = 2)
    {
        var sidDir = EnsureSidBin(volumeRoot, sid);
        var iBytes = iVersion == 1
            ? BuildIFileV1(originalPath, recordedSize, deletedAtUtc)
            : BuildIFileV2(originalPath, recordedSize, deletedAtUtc);

        File.WriteAllBytes(Path.Combine(sidDir, "$I" + key), iBytes);
        var rDir = Path.Combine(sidDir, "$R" + key);
        Directory.CreateDirectory(rDir);
        return rDir;
    }

    public static void CreateJunction(string junctionPath, string targetDir)
    {
        var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junctionPath}\" \"{targetDir}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var proc = Process.Start(psi)!;
        proc.WaitForExit(10_000);
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"mklink /J failed: {proc.StandardError.ReadToEnd()}");
        }
    }

    public void Dispose()
    {
        try
        {
            PathSafety.SafeDelete(RootDir);
        }
        catch
        {
            // Best-effort cleanup
        }
    }
}

public sealed class FakeVolumeEnumerator : IVolumeEnumerator
{
    private readonly List<VolumeDescriptor> _volumes;

    public FakeVolumeEnumerator(params VolumeDescriptor[] volumes)
    {
        _volumes = volumes.ToList();
    }

    public IReadOnlyList<VolumeDescriptor> EnumerateVolumes() => _volumes;
}

public sealed class FakeSidResolver : ISidResolver
{
    private readonly Dictionary<string, string> _map;
    private readonly bool _isAdmin;

    public FakeSidResolver(Dictionary<string, string>? map = null, bool isAdmin = true)
    {
        _map = map ?? new(StringComparer.OrdinalIgnoreCase);
        _isAdmin = isAdmin;
    }

    public (string? AccountName, bool IsResolved) ResolveSid(string sid)
    {
        return _map.TryGetValue(sid, out var name) ? (name, true) : (null, false);
    }

    public bool IsCurrentProcessAdministrator() => _isAdmin;
    public string GetCurrentUserName() => @"TESTPC\Alice";
}
