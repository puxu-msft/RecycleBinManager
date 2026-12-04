using RecycleBinManager.Server.Models;

namespace RecycleBinManager.Server.Services;

public sealed class WorkerLifecycleCoordinator
{
    private readonly ISidResolver _sidResolver;
    private readonly string? _controlToken;
    private int _exitCode = SupervisorExitCodes.Normal;
    private int _shutdownScheduled;

    public string InstanceId { get; } = Guid.NewGuid().ToString("N")[..12];
    public bool IsSupervised { get; }
    public string LastElevationOutcome { get; }
    public string? LastElevationMessage { get; }
    public int DesiredExitCode => Volatile.Read(ref _exitCode);

    public WorkerLifecycleCoordinator(CliOptions cli, ISidResolver sidResolver)
    {
        _sidResolver = sidResolver;
        IsSupervised = cli.IsSupervised;
        _controlToken = cli.ControlToken;

        var isAdmin = sidResolver.IsCurrentProcessAdministrator();
        LastElevationOutcome = cli.ElevationResult == "none" && isAdmin && cli.IsSupervised
            ? "elevated"
            : cli.ElevationResult;
        LastElevationMessage = cli.ElevationMessage;
    }

    public bool IsAdministrator => _sidResolver.IsCurrentProcessAdministrator();
    public bool CanElevateRestart => IsSupervised && !IsAdministrator;

    public bool ValidateControlToken(string? providedToken)
    {
        if (string.IsNullOrEmpty(_controlToken) || string.IsNullOrEmpty(providedToken))
            return false;

        return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.UTF8.GetBytes(_controlToken),
            System.Text.Encoding.UTF8.GetBytes(providedToken));
    }

    public (bool Accepted, int StatusCode, string Message) TryRequestElevateRestart(Action stopApplication, int delayMs = 150)
    {
        if (IsAdministrator)
            return (false, StatusCodes.Status400BadRequest, "当前服务已经以管理员权限运行，无需重复提权。");

        if (!IsSupervised)
            return (false, StatusCodes.Status409Conflict, "当前进程未由命令行 Wrapper 托管（可能使用了 --worker / --no-wrapper），不支持自动提权重启。请直接通过默认命令行入口启动。");

        if (Interlocked.CompareExchange(ref _shutdownScheduled, 1, 0) != 0)
            return (true, StatusCodes.Status202Accepted, "提权重启已在进行中。");

        Volatile.Write(ref _exitCode, SupervisorExitCodes.ElevateRestart);

        _ = Task.Run(async () =>
        {
            if (delayMs > 0)
                await Task.Delay(delayMs);
            stopApplication();
        });

        return (true, StatusCodes.Status202Accepted, "正在关闭标准权限工作进程并请求提权重启，请在 Windows UAC 弹窗中确认。");
    }

    public (bool Accepted, int StatusCode, string Message) TryRequestGracefulShutdown(string? providedToken, Action stopApplication, int delayMs = 50)
    {
        if (!ValidateControlToken(providedToken))
            return (false, StatusCodes.Status403Forbidden, "无效的控制令牌。");

        if (Interlocked.CompareExchange(ref _shutdownScheduled, 1, 0) != 0)
            return (true, StatusCodes.Status202Accepted, "正在关闭工作进程。");

        Volatile.Write(ref _exitCode, SupervisorExitCodes.Normal);

        _ = Task.Run(async () =>
        {
            if (delayMs > 0)
                await Task.Delay(delayMs);
            stopApplication();
        });

        return (true, StatusCodes.Status202Accepted, "已接受关闭指令。");
    }

    public SystemStatusResponse BuildSystemStatus(ScanSnapshot snapshot)
    {
        var restrictedVolumes = snapshot.Volumes
            .Where(v => v.IsReady && v.RecycleBinExists && !v.RecycleBinAccessible)
            .ToList();
        var restrictedBins = snapshot.UserBins
            .Where(u => !u.IsAccessible)
            .ToList();

        var details = new List<string>();
        foreach (var vol in restrictedVolumes)
        {
            details.Add($"卷 {vol.RootPath.TrimEnd('\\')} ($Recycle.Bin): {vol.AccessError ?? "权限不足"}");
        }
        foreach (var bin in restrictedBins)
        {
            var userLabel = bin.IsResolved && !string.IsNullOrWhiteSpace(bin.AccountName)
                ? $"{bin.AccountName} ({bin.Sid})"
                : bin.Sid;
            details.Add($"{bin.VolumeRoot.TrimEnd('\\')} / {userLabel}: {bin.AccessError ?? "权限不足"}");
        }

        return new SystemStatusResponse
        {
            InstanceId = InstanceId,
            IsAdministrator = snapshot.IsAdministrator,
            CurrentUser = snapshot.CurrentUser,
            IsSupervised = IsSupervised,
            CanElevateRestart = IsSupervised && !snapshot.IsAdministrator,
            LastElevationOutcome = LastElevationOutcome,
            LastElevationMessage = LastElevationMessage,
            HasAccessRestrictions = restrictedVolumes.Count > 0 || restrictedBins.Count > 0,
            RestrictedVolumeCount = restrictedVolumes.Count,
            RestrictedUserBinCount = restrictedBins.Count,
            RestrictedDetails = details
        };
    }
}
