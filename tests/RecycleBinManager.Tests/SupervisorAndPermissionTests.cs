using System.ComponentModel;
using RecycleBinManager.Server.Models;
using RecycleBinManager.Server.Services;
using Xunit;

namespace RecycleBinManager.Tests;

public class SupervisorAndPermissionTests
{
    private sealed class FakeWorkerHandle : IWorkerHandle
    {
        private readonly TaskCompletionSource<int> _exitTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int? ProcessId { get; init; } = 12345;
        public bool IsElevated { get; init; }
        public bool HasExited => _exitTcs.Task.IsCompleted;
        public bool ForceKilled { get; private set; }

        public FakeWorkerHandle(int? immediateExitCode = null, bool isElevated = false)
        {
            IsElevated = isElevated;
            if (immediateExitCode.HasValue)
            {
                _exitTcs.TrySetResult(immediateExitCode.Value);
            }
        }

        public void Complete(int exitCode) => _exitTcs.TrySetResult(exitCode);
        public Task<int> WaitForExitAsync(CancellationToken cancellationToken = default) => _exitTcs.Task;
        public void TryForceKill()
        {
            ForceKilled = true;
            _exitTcs.TrySetResult(-1);
        }
        public void Dispose() { }
    }

    private sealed class ScriptedLauncher : IWorkerProcessLauncher
    {
        private readonly Queue<Func<WorkerLaunchRequest, IWorkerHandle>> _steps = new();
        public List<WorkerLaunchRequest> Launched { get; } = [];

        public void Enqueue(Func<WorkerLaunchRequest, IWorkerHandle> step) => _steps.Enqueue(step);

        public IWorkerHandle StartWorker(WorkerLaunchRequest request)
        {
            Launched.Add(request);
            if (_steps.Count == 0)
                throw new InvalidOperationException("Unexpected extra worker launch.");
            return _steps.Dequeue()(request);
        }
    }

    private sealed class FakeShutdownClient : IWorkerShutdownClient
    {
        public List<(string Host, int Port, string Token)> Calls { get; } = [];
        public Action<string, int, string>? OnShutdown { get; set; }

        public Task<bool> RequestShutdownAsync(string host, int port, string controlToken, CancellationToken cancellationToken = default)
        {
            Calls.Add((host, port, controlToken));
            OnShutdown?.Invoke(host, port, controlToken);
            return Task.FromResult(true);
        }
    }

    [Fact]
    public void CommandLineBuilder_QuotesSpacesQuotesAndTrailingBackslashes()
    {
        Assert.Equal("--worker", CommandLineBuilder.QuoteArgument("--worker"));
        Assert.Equal("\"\"", CommandLineBuilder.QuoteArgument(""));
        Assert.Equal("\"C:\\My Folder\\App.dll\"", CommandLineBuilder.QuoteArgument(@"C:\My Folder\App.dll"));
        Assert.Equal("\"C:\\My Folder\\\\\"", CommandLineBuilder.QuoteArgument(@"C:\My Folder\"));
        Assert.Equal("\"say \\\"hi\\\"\"", CommandLineBuilder.QuoteArgument("say \"hi\""));
    }

    [Fact]
    public void CliOptions_ParsesSupervisorAndWorkerFlagsAndBase64Message()
    {
        var encoded = CliOptions.EncodeBase64Url("提权失败：测试消息");
        var cli = CliOptions.Parse([
            "--host", "127.0.0.1",
            "--port", "6123",
            "--worker",
            "--supervised",
            "--no-open",
            "--control-token", "tok-abc",
            "--elevation-result", "failed",
            "--elevation-message-b64", encoded
        ]);

        Assert.Equal("127.0.0.1", cli.Host);
        Assert.Equal(6123, cli.EffectivePort);
        Assert.True(cli.RunAsWorker);
        Assert.True(cli.IsSupervised);
        Assert.True(cli.NoOpen);
        Assert.Equal("tok-abc", cli.ControlToken);
        Assert.Equal("failed", cli.ElevationResult);
        Assert.Equal("提权失败：测试消息", cli.ElevationMessage);
    }

    [Fact]
    public void WindowsWorkerProcessLauncher_BuildsArgsForDotnetAndExeModes()
    {
        var req = new WorkerLaunchRequest
        {
            Host = "127.0.0.1",
            Port = 5178,
            Elevated = true,
            OpenBrowser = false,
            ControlToken = "tok123",
            ElevationResult = "elevated"
        };

        var dotnetLauncher = new WindowsWorkerProcessLauncher(@"C:\Program Files\dotnet\dotnet.exe", @"D:\My App\RecycleBinManager.dll");
        var dotnetArgs = dotnetLauncher.BuildWorkerArguments(req);
        Assert.Equal(@"D:\My App\RecycleBinManager.dll", dotnetArgs[0]);
        Assert.Contains("--worker", dotnetArgs);
        Assert.Contains("--supervised", dotnetArgs);
        Assert.Contains("--no-open", dotnetArgs);

        var exeLauncher = new WindowsWorkerProcessLauncher(@"D:\My App\RecycleBinManager.exe");
        var exeArgs = exeLauncher.BuildWorkerArguments(req);
        Assert.Equal("--worker", exeArgs[0]);
        Assert.DoesNotContain(@"D:\My App\RecycleBinManager.dll", exeArgs);
    }

    [Fact]
    public void WindowsWorkerProcessLauncher_ResolveEntryDllPath_PrefersExistingCmdArgAndFallsBackToBaseDirectory()
    {
        using var ws = new TempTestWorkspace();
        var cmdDllDir = Path.Combine(ws.RootDir, "cmd");
        var baseDir = Path.Combine(ws.RootDir, "base");
        Directory.CreateDirectory(cmdDllDir);
        Directory.CreateDirectory(baseDir);

        var cmdDll = Path.Combine(cmdDllDir, "RecycleBinManager.dll");
        var fallbackDll = Path.Combine(baseDir, "RecycleBinManager.dll");
        File.WriteAllBytes(cmdDll, [0x00]);
        File.WriteAllBytes(fallbackDll, [0x00]);

        // 1. Explicit path always takes precedence
        Assert.Equal(
            @"D:\Explicit\App.dll",
            WindowsWorkerProcessLauncher.ResolveEntryDllPath(@"D:\Explicit\App.dll", [cmdDll], baseDir, "RecycleBinManager"));

        // 2. Existing .dll in command-line args[0] is resolved and normalized to full path
        var unnormalizedCmdDll = Path.Combine(cmdDllDir, ".", "RecycleBinManager.dll");
        Assert.Equal(
            Path.GetFullPath(cmdDll),
            WindowsWorkerProcessLauncher.ResolveEntryDllPath(null, [unnormalizedCmdDll, "--port", "5178"], baseDir, "RecycleBinManager"));

        // 3. Non-.dll or missing args[0] falls back to AppContext.BaseDirectory + <AssemblyName>.dll
        Assert.Equal(
            Path.GetFullPath(fallbackDll),
            WindowsWorkerProcessLauncher.ResolveEntryDllPath(null, [@"C:\missing\nope.exe"], baseDir, "RecycleBinManager"));
        Assert.Equal(
            Path.GetFullPath(fallbackDll),
            WindowsWorkerProcessLauncher.ResolveEntryDllPath(null, [Path.Combine(ws.RootDir, "missing.dll")], baseDir, "RecycleBinManager"));

        // 4. Returns null when neither command-line arg nor fallback exists
        Assert.Null(WindowsWorkerProcessLauncher.ResolveEntryDllPath(null, [Path.Combine(ws.RootDir, "missing.dll")], baseDir, "OtherAssembly"));
    }

    [Fact]
    public async Task SupervisorRunner_ExitCode42_TriggersElevationOnSamePortWithoutReopeningBrowser()
    {
        var launcher = new ScriptedLauncher();
        launcher.Enqueue(_ => new FakeWorkerHandle(SupervisorExitCodes.ElevateRestart, isElevated: false));
        launcher.Enqueue(_ => new FakeWorkerHandle(SupervisorExitCodes.Normal, isElevated: true));

        var shutdownClient = new FakeShutdownClient();
        var log = new StringWriter();
        var runner = new SupervisorRunner(launcher, shutdownClient, log, portResolver: () => 5288);

        var code = await runner.RunAsync(CliOptions.Parse([]));

        Assert.Equal(SupervisorExitCodes.Normal, code);
        Assert.Equal(2, launcher.Launched.Count);

        // First launch: standard, opens browser, fixed port 5288
        Assert.False(launcher.Launched[0].Elevated);
        Assert.True(launcher.Launched[0].OpenBrowser);
        Assert.Equal(5288, launcher.Launched[0].Port);
        Assert.Equal("none", launcher.Launched[0].ElevationResult);

        // Second launch: elevated, same port, --no-open
        Assert.True(launcher.Launched[1].Elevated);
        Assert.False(launcher.Launched[1].OpenBrowser);
        Assert.Equal(5288, launcher.Launched[1].Port);
        Assert.Equal("elevated", launcher.Launched[1].ElevationResult);
        Assert.NotEqual(launcher.Launched[0].ControlToken, launcher.Launched[1].ControlToken);
    }

    [Fact]
    public async Task SupervisorRunner_UacCancelled1223_FallsBackToStandardWorkerWithCancelledOutcome()
    {
        var launcher = new ScriptedLauncher();
        launcher.Enqueue(_ => new FakeWorkerHandle(SupervisorExitCodes.ElevateRestart, isElevated: false));
        launcher.Enqueue(_ => throw new Win32Exception(SupervisorRunner.ErrorCancelled, "The operation was canceled by the user."));
        launcher.Enqueue(_ => new FakeWorkerHandle(SupervisorExitCodes.Normal, isElevated: false));

        var shutdownClient = new FakeShutdownClient();
        var log = new StringWriter();
        var runner = new SupervisorRunner(launcher, shutdownClient, log, portResolver: () => 5290);

        var code = await runner.RunAsync(CliOptions.Parse(["--no-open"]));

        Assert.Equal(SupervisorExitCodes.Normal, code);
        Assert.Equal(3, launcher.Launched.Count);
        Assert.False(launcher.Launched[0].Elevated);
        Assert.True(launcher.Launched[1].Elevated);
        Assert.False(launcher.Launched[2].Elevated);
        Assert.Equal(5290, launcher.Launched[2].Port);
        Assert.False(launcher.Launched[2].OpenBrowser);
        Assert.Equal("cancelled", launcher.Launched[2].ElevationResult);
        Assert.Contains("取消了 UAC", log.ToString());
    }

    [Fact]
    public async Task SupervisorRunner_ElevationFailure_FallsBackToStandardWorkerWithFailedOutcome()
    {
        var launcher = new ScriptedLauncher();
        launcher.Enqueue(_ => throw new InvalidOperationException("elevation blocked by policy"));
        launcher.Enqueue(_ => new FakeWorkerHandle(SupervisorExitCodes.Normal, isElevated: false));

        var runner = new SupervisorRunner(launcher, new FakeShutdownClient(), new StringWriter(), portResolver: () => 5291);
        var code = await runner.RunAsync(CliOptions.Parse(["--elevate", "--no-open"]));

        Assert.Equal(SupervisorExitCodes.Normal, code);
        Assert.Equal(2, launcher.Launched.Count);
        Assert.True(launcher.Launched[0].Elevated);
        Assert.False(launcher.Launched[1].Elevated);
        Assert.Equal("failed", launcher.Launched[1].ElevationResult);
        Assert.Contains("elevation blocked by policy", launcher.Launched[1].ElevationMessage);
    }

    [Fact]
    public async Task SupervisorRunner_CancellationToken_NotifiesElevatedWorkerViaHttpShutdown()
    {
        var elevatedHandle = new FakeWorkerHandle(immediateExitCode: null, isElevated: true);
        var launcher = new ScriptedLauncher();
        launcher.Enqueue(_ => elevatedHandle);

        var shutdownClient = new FakeShutdownClient
        {
            OnShutdown = (_, _, _) => elevatedHandle.Complete(SupervisorExitCodes.Normal)
        };

        using var cts = new CancellationTokenSource();
        var runner = new SupervisorRunner(launcher, shutdownClient, new StringWriter(), portResolver: () => 5292);

        var runTask = runner.RunAsync(CliOptions.Parse(["--elevate", "--no-open"]), cts.Token);
        await Task.Delay(50);
        cts.Cancel();
        var code = await runTask;

        Assert.Equal(SupervisorExitCodes.Normal, code);
        Assert.Single(shutdownClient.Calls);
        Assert.Equal(5292, shutdownClient.Calls[0].Port);
        Assert.Equal(launcher.Launched[0].ControlToken, shutdownClient.Calls[0].Token);
        Assert.False(elevatedHandle.ForceKilled);
    }

    [Fact]
    public void PermissionClassifier_AccuratelyClassifiesOsPermissionVsSecurityExceptions()
    {
        Assert.True(PermissionClassifier.RequiresElevation(new UnauthorizedAccessException("Access denied"), isAdministrator: false));
        Assert.False(PermissionClassifier.RequiresElevation(new UnauthorizedAccessException("Access denied"), isAdministrator: true));

        Assert.True(PermissionClassifier.RequiresElevation(new Win32Exception(5), isAdministrator: false));
        Assert.True(PermissionClassifier.RequiresElevation(new Win32Exception(1314), isAdministrator: false));
        Assert.False(PermissionClassifier.RequiresElevation(new Win32Exception(2), isAdministrator: false));

        var ioAccessDenied = new IOException("denied", unchecked((int)0x80070005));
        Assert.True(PermissionClassifier.RequiresElevation(ioAccessDenied, isAdministrator: false));
        Assert.True(PermissionClassifier.RequiresElevation(new Exception("outer", ioAccessDenied), isAdministrator: false));

        // Security boundary exceptions must NOT be reported as requiring elevation
        var secEx = new RecycleBinSecurityException("检测到路径穿越尝试。");
        Assert.False(PermissionClassifier.RequiresElevation(secEx, isAdministrator: false));
        Assert.False(PermissionClassifier.IsPermissionError(secEx));
    }

    [Fact]
    public async Task WorkerLifecycleCoordinator_HandlesElevateShutdownAndAccessRestrictionSummary()
    {
        var cli = CliOptions.Parse(["--worker", "--supervised", "--control-token", "secret-token-1"]);
        var coord = new WorkerLifecycleCoordinator(cli, new FakeSidResolver(isAdmin: false));

        Assert.True(coord.CanElevateRestart);
        Assert.Equal(SupervisorExitCodes.Normal, coord.DesiredExitCode);

        // Wrong shutdown token -> 403
        var badShutdown = coord.TryRequestGracefulShutdown("wrong-token", () => { }, delayMs: 0);
        Assert.False(badShutdown.Accepted);
        Assert.Equal(403, badShutdown.StatusCode);

        // Request elevate -> 202 and exit code 42
        var stoppedTcs = new TaskCompletionSource();
        var elev = coord.TryRequestElevateRestart(() => stoppedTcs.TrySetResult(), delayMs: 10);
        Assert.True(elev.Accepted);
        Assert.Equal(202, elev.StatusCode);
        Assert.Equal(SupervisorExitCodes.ElevateRestart, coord.DesiredExitCode);
        await stoppedTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Unsupervised worker cannot elevate -> 409
        var unsupCoord = new WorkerLifecycleCoordinator(CliOptions.Parse(["--worker"]), new FakeSidResolver(isAdmin: false));
        var unsupElev = unsupCoord.TryRequestElevateRestart(() => { }, delayMs: 0);
        Assert.False(unsupElev.Accepted);
        Assert.Equal(409, unsupElev.StatusCode);

        // Admin worker cannot elevate -> 400
        var adminCoord = new WorkerLifecycleCoordinator(cli, new FakeSidResolver(isAdmin: true));
        Assert.False(adminCoord.CanElevateRestart);
        var adminElev = adminCoord.TryRequestElevateRestart(() => { }, delayMs: 0);
        Assert.False(adminElev.Accepted);
        Assert.Equal(400, adminElev.StatusCode);

        // Graceful shutdown with valid token -> 202 and exit code 0
        var shutdownCoord = new WorkerLifecycleCoordinator(cli, new FakeSidResolver(isAdmin: true));
        var shutTcs = new TaskCompletionSource();
        var shutRes = shutdownCoord.TryRequestGracefulShutdown("secret-token-1", () => shutTcs.TrySetResult(), delayMs: 10);
        Assert.True(shutRes.Accepted);
        Assert.Equal(202, shutRes.StatusCode);
        Assert.Equal(SupervisorExitCodes.Normal, shutdownCoord.DesiredExitCode);
        await shutTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Access restriction summary
        var snap = new ScanSnapshot
        {
            ScannedAtUtc = DateTimeOffset.UtcNow,
            IsAdministrator = false,
            CurrentUser = @"TEST\User",
            Volumes =
            [
                new VolumeInfo
                {
                    RootPath = @"C:\",
                    IsReady = true,
                    RecycleBinExists = true,
                    RecycleBinAccessible = false,
                    AccessError = "拒绝访问"
                }
            ],
            UserBins =
            [
                new UserBinInfo
                {
                    VolumeRoot = @"D:\",
                    Sid = "S-1-5-21-999",
                    IsAccessible = false,
                    AccessError = "权限不足",
                    BinPath = @"D:\$Recycle.Bin\S-1-5-21-999"
                }
            ],
            Items = [],
            ItemsById = new Dictionary<string, RecycleItem>()
        };

        var status = coord.BuildSystemStatus(snap);
        Assert.True(status.HasAccessRestrictions);
        Assert.Equal(1, status.RestrictedVolumeCount);
        Assert.Equal(1, status.RestrictedUserBinCount);
        Assert.Equal(2, status.RestrictedDetails.Count);
    }
}
