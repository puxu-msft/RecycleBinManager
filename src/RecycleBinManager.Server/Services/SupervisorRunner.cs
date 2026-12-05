using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;

namespace RecycleBinManager.Server.Services;

public sealed record WorkerLaunchRequest
{
    public required string Host { get; init; }
    public required int Port { get; init; }
    public required bool Elevated { get; init; }
    public required bool OpenBrowser { get; init; }
    public required string ControlToken { get; init; }
    public required string ElevationResult { get; init; }
    public string? ElevationMessage { get; init; }
}

public interface IWorkerHandle : IDisposable
{
    int? ProcessId { get; }
    bool IsElevated { get; }
    bool HasExited { get; }
    Task<int> WaitForExitAsync(CancellationToken cancellationToken = default);
    void TryForceKill();
}

public interface IWorkerProcessLauncher
{
    IWorkerHandle StartWorker(WorkerLaunchRequest request);
}

public interface IWorkerShutdownClient
{
    Task<bool> RequestShutdownAsync(string host, int port, string controlToken, CancellationToken cancellationToken = default);
}

public sealed class ProcessWorkerHandle : IWorkerHandle
{
    private readonly Process _process;

    public ProcessWorkerHandle(Process process, bool isElevated)
    {
        _process = process;
        IsElevated = isElevated;
    }

    public int? ProcessId
    {
        get
        {
            try { return _process.Id; }
            catch { return null; }
        }
    }

    public bool IsElevated { get; }

    public bool HasExited
    {
        get
        {
            try { return _process.HasExited; }
            catch { return true; }
        }
    }

    public async Task<int> WaitForExitAsync(CancellationToken cancellationToken = default)
    {
        await _process.WaitForExitAsync(cancellationToken);
        try
        {
            return _process.ExitCode;
        }
        catch
        {
            return SupervisorExitCodes.Normal;
        }
    }

    public void TryForceKill()
    {
        try
        {
            if (!_process.HasExited)
                _process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Expected when standard supervisor cannot kill an elevated child directly
        }
    }

    public void Dispose()
    {
        _process.Dispose();
    }
}

public sealed class WindowsWorkerProcessLauncher : IWorkerProcessLauncher
{
    private readonly string _executablePath;
    private readonly string? _entryDllPath;

    public WindowsWorkerProcessLauncher(string? executablePath = null, string? entryDllPath = null)
    {
        _executablePath = executablePath ?? Environment.ProcessPath
            ?? throw new InvalidOperationException("无法确定当前可执行文件路径。");

        var exeName = Path.GetFileName(_executablePath);
        if (string.Equals(exeName, "dotnet.exe", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(exeName, "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            _entryDllPath = ResolveEntryDllPath(
                entryDllPath,
                Environment.GetCommandLineArgs(),
                AppContext.BaseDirectory,
                Assembly.GetEntryAssembly()?.GetName().Name);

            if (string.IsNullOrWhiteSpace(_entryDllPath))
                throw new InvalidOperationException("通过 dotnet 启动时未能确定入口程序集路径。");
        }
    }

    public static string? ResolveEntryDllPath(
        string? explicitEntryDllPath,
        IReadOnlyList<string>? commandLineArgs,
        string? baseDirectory,
        string? entryAssemblyName)
    {
        if (!string.IsNullOrWhiteSpace(explicitEntryDllPath))
            return explicitEntryDllPath;

        if (commandLineArgs is { Count: > 0 })
        {
            var firstArg = commandLineArgs[0];
            if (!string.IsNullOrWhiteSpace(firstArg) &&
                firstArg.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var fullPath = Path.GetFullPath(firstArg);
                    if (File.Exists(fullPath))
                        return fullPath;
                }
                catch
                {
                    // Fall through to AppContext.BaseDirectory strategy
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(baseDirectory) && !string.IsNullOrWhiteSpace(entryAssemblyName))
        {
            try
            {
                var candidate = Path.GetFullPath(Path.Combine(baseDirectory, entryAssemblyName + ".dll"));
                if (File.Exists(candidate))
                    return candidate;
            }
            catch
            {
                // Ignore invalid path characters
            }
        }

        return null;
    }

    public List<string> BuildWorkerArguments(WorkerLaunchRequest request)
    {
        var args = new List<string>();
        if (!string.IsNullOrWhiteSpace(_entryDllPath))
        {
            args.Add(_entryDllPath);
        }

        args.Add("--worker");
        args.Add("--supervised");
        args.Add("--host");
        args.Add(request.Host);
        args.Add("--port");
        args.Add(request.Port.ToString());
        args.Add("--control-token");
        args.Add(request.ControlToken);
        args.Add("--elevation-result");
        args.Add(request.ElevationResult);

        if (!string.IsNullOrWhiteSpace(request.ElevationMessage))
        {
            args.Add("--elevation-message-b64");
            args.Add(CliOptions.EncodeBase64Url(request.ElevationMessage));
        }

        if (!request.OpenBrowser)
        {
            args.Add("--no-open");
        }

        return args;
    }

    public IWorkerHandle StartWorker(WorkerLaunchRequest request)
    {
        var argsList = BuildWorkerArguments(request);
        var joinedArgs = CommandLineBuilder.JoinArguments(argsList);

        var psi = new ProcessStartInfo
        {
            FileName = _executablePath,
            Arguments = joinedArgs,
            WorkingDirectory = Environment.CurrentDirectory
        };

        if (request.Elevated)
        {
            psi.UseShellExecute = true;
            psi.Verb = "runas";
            psi.WindowStyle = ProcessWindowStyle.Hidden;
        }
        else
        {
            psi.UseShellExecute = false;
        }

        var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("无法启动 RecycleBinManager 工作进程。");

        return new ProcessWorkerHandle(proc, request.Elevated);
    }
}

public sealed class HttpWorkerShutdownClient : IWorkerShutdownClient
{
    private readonly HttpClient _httpClient;

    public HttpWorkerShutdownClient(HttpClient? httpClient = null)
    {
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
    }

    public async Task<bool> RequestShutdownAsync(string host, int port, string controlToken, CancellationToken cancellationToken = default)
    {
        try
        {
            var url = $"http://{host}:{port}/api/system/shutdown";
            using var msg = new HttpRequestMessage(HttpMethod.Post, url);
            msg.Headers.Add("X-Control-Token", controlToken);
            using var resp = await _httpClient.SendAsync(msg, cancellationToken);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }
}

public sealed class SupervisorRunner
{
    public const int ErrorCancelled = 1223;

    private readonly IWorkerProcessLauncher _launcher;
    private readonly IWorkerShutdownClient _shutdownClient;
    private readonly TextWriter _output;
    private readonly Func<int> _portResolver;
    private readonly TimeSpan _shutdownWaitTimeout;

    public SupervisorRunner(
        IWorkerProcessLauncher launcher,
        IWorkerShutdownClient shutdownClient,
        TextWriter? output = null,
        Func<int>? portResolver = null,
        TimeSpan? shutdownWaitTimeout = null)
    {
        _launcher = launcher;
        _shutdownClient = shutdownClient;
        _output = output ?? Console.Out;
        _portResolver = portResolver ?? (() => SelectAvailablePort(5178));
        _shutdownWaitTimeout = shutdownWaitTimeout ?? TimeSpan.FromSeconds(8);
    }

    public static int SelectAvailablePort(int preferredPort)
    {
        if (IsPortAvailable(preferredPort))
            return preferredPort;

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static bool IsPortAvailable(int port)
    {
        try
        {
            using var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            listener.Stop();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task<int> RunAsync(CliOptions cli, CancellationToken cancellationToken = default)
    {
        var sessionPort = cli.RequestedPort ?? _portResolver();
        var host = cli.Host;
        bool wantElevated = cli.StartElevated;
        bool openBrowser = !cli.NoOpen;
        string elevationResult = wantElevated ? "elevated" : "none";
        string? elevationMessage = null;

        _output.WriteLine($"[Wrapper] RecycleBinManager 托管模式已启动，固定地址 http://{host}:{sessionPort}（按 Ctrl+C 优雅退出）");

        while (!cancellationToken.IsCancellationRequested)
        {
            var token = Guid.NewGuid().ToString("N");
            var request = new WorkerLaunchRequest
            {
                Host = host,
                Port = sessionPort,
                Elevated = wantElevated,
                OpenBrowser = openBrowser,
                ControlToken = token,
                ElevationResult = elevationResult,
                ElevationMessage = elevationMessage
            };

            IWorkerHandle worker;
            try
            {
                if (wantElevated)
                {
                    _output.WriteLine($"[Wrapper] 正在通过 Windows UAC 拉起管理员权限工作进程（端口 {sessionPort}）...");
                }
                else
                {
                    _output.WriteLine($"[Wrapper] 正在启动标准权限工作进程（端口 {sessionPort}）...");
                }

                worker = _launcher.StartWorker(request);
            }
            catch (Win32Exception ex) when (wantElevated && ex.NativeErrorCode == ErrorCancelled)
            {
                _output.WriteLine("[Wrapper] 用户取消了 UAC 提权请求，正在自动恢复标准权限服务...");
                wantElevated = false;
                openBrowser = false;
                elevationResult = "cancelled";
                elevationMessage = "用户取消了 Windows UAC 提权确认，已继续以标准权限运行。";
                continue;
            }
            catch (Exception ex) when (wantElevated)
            {
                _output.WriteLine($"[Wrapper] 管理员提权启动失败（{ex.Message}），正在自动回退到标准权限服务...");
                wantElevated = false;
                openBrowser = false;
                elevationResult = "failed";
                elevationMessage = $"提权启动失败: {ex.Message}";
                continue;
            }

            // Never re-open browser on subsequent restarts
            openBrowser = false;

            if (wantElevated)
            {
                _output.WriteLine($"[Wrapper] 管理员权限工作进程已启动（PID={worker.ProcessId?.ToString() ?? "未知"}），访问地址保持 http://{host}:{sessionPort}");
            }

            using (worker)
            {
                var exitCode = await WaitWorkerWithCancellationAsync(worker, host, sessionPort, token, cancellationToken);

                if (cancellationToken.IsCancellationRequested)
                {
                    _output.WriteLine("[Wrapper] 已收到退出信号，托管进程结束。");
                    return SupervisorExitCodes.Normal;
                }

                if (exitCode == SupervisorExitCodes.ElevateRestart)
                {
                    _output.WriteLine($"[Wrapper] 工作进程请求提权重启（退出码 {SupervisorExitCodes.ElevateRestart}），端口 {sessionPort} 已释放，准备拉起管理员权限实例...");
                    wantElevated = true;
                    elevationResult = "elevated";
                    elevationMessage = null;
                    continue;
                }

                if (exitCode == SupervisorExitCodes.Normal)
                {
                    _output.WriteLine("[Wrapper] 工作进程已正常退出。");
                    return SupervisorExitCodes.Normal;
                }

                _output.WriteLine($"[Wrapper] 工作进程异常退出（退出码 {exitCode}）。");
                return exitCode;
            }
        }

        return SupervisorExitCodes.Normal;
    }

    private async Task<int> WaitWorkerWithCancellationAsync(
        IWorkerHandle worker,
        string host,
        int port,
        string token,
        CancellationToken cancellationToken)
    {
        var waitTask = worker.WaitForExitAsync(CancellationToken.None);
        var cancelTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var reg = cancellationToken.Register(() => cancelTcs.TrySetResult());

        var completed = await Task.WhenAny(waitTask, cancelTcs.Task);
        if (completed == waitTask)
        {
            return await waitTask;
        }

        _output.WriteLine("[Wrapper] 正在通知工作进程优雅关闭...");
        using var shutdownCts = new CancellationTokenSource(_shutdownWaitTimeout);
        var notified = await _shutdownClient.RequestShutdownAsync(host, port, token, shutdownCts.Token);

        if (!notified && !worker.IsElevated)
        {
            worker.TryForceKill();
        }

        var timeoutTask = Task.Delay(_shutdownWaitTimeout);
        var finished = await Task.WhenAny(waitTask, timeoutTask);
        if (finished == waitTask)
        {
            return await waitTask;
        }

        if (!worker.IsElevated)
        {
            worker.TryForceKill();
        }
        else
        {
            _output.WriteLine("[Wrapper] 等待管理员工作进程退出超时，请手动确认其状态。");
        }

        return SupervisorExitCodes.Normal;
    }
}
