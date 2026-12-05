using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.FileProviders;
using RecycleBinManager.Server.Models;
using RecycleBinManager.Server.Services;

var cli = CliOptions.Parse(args);

if (!cli.RunAsWorker)
{
    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        cts.Cancel();
    };

    var launcher = new WindowsWorkerProcessLauncher();
    var shutdownClient = new HttpWorkerShutdownClient();
    var supervisor = new SupervisorRunner(launcher, shutdownClient, Console.Out);
    return await supervisor.RunAsync(cli, cts.Token);
}

var webRootPath = ResolveWebRootPath();
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    WebRootPath = webRootPath,
    ContentRootPath = AppContext.BaseDirectory
});

var effectivePort = cli.EffectivePort;
builder.WebHost.UseUrls($"http://{cli.Host}:{effectivePort}");
builder.Logging.SetMinimumLevel(LogLevel.Warning);

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

builder.Services.AddSingleton(cli);
builder.Services.AddSingleton<IVolumeEnumerator, WindowsVolumeEnumerator>();
builder.Services.AddSingleton<ISidResolver, WindowsSidResolver>();
builder.Services.AddSingleton<INativeFileMetadataProvider, WindowsNativeFileMetadataProvider>();
builder.Services.AddSingleton<IAuditLogStore>(_ => new AuditLogStore());
builder.Services.AddSingleton<WorkerLifecycleCoordinator>();
builder.Services.AddSingleton<RecycleBinScanner>();
builder.Services.AddSingleton<PresetStore>();
builder.Services.AddSingleton<RecycleBinOperations>();

var app = builder.Build();

// Static files & SPA fallback
if (Directory.Exists(webRootPath))
{
    var fileProvider = new PhysicalFileProvider(webRootPath);
    app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = fileProvider });
    app.UseStaticFiles(new StaticFileOptions { FileProvider = fileProvider });
}

var api = app.MapGroup("/api");

// System status & elevation/lifecycle control endpoints
api.MapGet("/system/status", (RecycleBinScanner scanner, WorkerLifecycleCoordinator lifecycle) =>
{
    var snap = scanner.GetOrScanSnapshot();
    return Results.Ok(lifecycle.BuildSystemStatus(snap));
});

api.MapPost("/system/elevate", (WorkerLifecycleCoordinator lifecycle, IHostApplicationLifetime lifetime) =>
{
    var (accepted, statusCode, message, auditId) = lifecycle.TryRequestElevateRestart(() => lifetime.StopApplication());
    return Results.Json(new
    {
        accepted,
        status = accepted ? "elevating" : "rejected",
        instanceId = lifecycle.InstanceId,
        auditId,
        message
    }, statusCode: statusCode);
});

api.MapPost("/system/shutdown", (HttpContext http, WorkerLifecycleCoordinator lifecycle, IHostApplicationLifetime lifetime) =>
{
    var token = http.Request.Headers["X-Control-Token"].FirstOrDefault();
    var (accepted, statusCode, message) = lifecycle.TryRequestGracefulShutdown(token, () => lifetime.StopApplication());
    return Results.Json(new
    {
        accepted,
        instanceId = lifecycle.InstanceId,
        message
    }, statusCode: statusCode);
});

// System & Scan endpoints
api.MapGet("/overview", (RecycleBinScanner scanner, WorkerLifecycleCoordinator lifecycle) =>
{
    var snap = scanner.GetOrScanSnapshot();
    var stats = ItemQueryEngine.ComputeStats(snap.Items);
    var system = lifecycle.BuildSystemStatus(snap);
    return Results.Ok(new
    {
        snap.ScannedAtUtc,
        snap.ScanDurationMs,
        snap.IsAdministrator,
        snap.CurrentUser,
        system.InstanceId,
        system.IsSupervised,
        system.CanElevateRestart,
        system.LastElevationOutcome,
        system.LastElevationMessage,
        system.HasAccessRestrictions,
        system.RestrictedVolumeCount,
        system.RestrictedUserBinCount,
        system.RestrictedDetails,
        snap.Volumes,
        snap.UserBins,
        stats
    });
});

api.MapPost("/scan/refresh", (string? volume, RecycleBinScanner scanner, WorkerLifecycleCoordinator lifecycle) =>
{
    var snap = string.IsNullOrWhiteSpace(volume)
        ? scanner.RefreshAll()
        : scanner.RefreshVolume(volume);
    var stats = ItemQueryEngine.ComputeStats(snap.Items);
    var system = lifecycle.BuildSystemStatus(snap);
    return Results.Ok(new
    {
        snap.ScannedAtUtc,
        snap.ScanDurationMs,
        snap.IsAdministrator,
        snap.CurrentUser,
        system.InstanceId,
        system.IsSupervised,
        system.CanElevateRestart,
        system.LastElevationOutcome,
        system.LastElevationMessage,
        system.HasAccessRestrictions,
        system.RestrictedVolumeCount,
        system.RestrictedUserBinCount,
        system.RestrictedDetails,
        snap.Volumes,
        snap.UserBins,
        stats
    });
});

// Query, Select-All IDs, Stats, Export
api.MapPost("/items/query", (ItemQueryRequest request, RecycleBinScanner scanner) =>
{
    try
    {
        var snap = scanner.GetOrScanSnapshot();
        var response = ItemQueryEngine.Query(snap, request);
        return Results.Ok(response);
    }
    catch (QueryValidationException ex)
    {
        return Results.BadRequest(new { error = ex.Message, field = ex.Field });
    }
});

api.MapPost("/items/select-ids", (ItemQueryRequest request, RecycleBinScanner scanner) =>
{
    try
    {
        var snap = scanner.GetOrScanSnapshot();
        var response = ItemQueryEngine.SelectIds(snap, request.Filter, request.Sort);
        return Results.Ok(response);
    }
    catch (QueryValidationException ex)
    {
        return Results.BadRequest(new { error = ex.Message, field = ex.Field });
    }
});

api.MapPost("/stats", (ItemQueryRequest? request, RecycleBinScanner scanner) =>
{
    try
    {
        var snap = scanner.GetOrScanSnapshot();
        var items = request?.Filter is not null
            ? ItemQueryEngine.Filter(snap.Items, request.Filter)
            : snap.Items;
        var stats = ItemQueryEngine.ComputeStats(items);
        return Results.Ok(stats);
    }
    catch (QueryValidationException ex)
    {
        return Results.BadRequest(new { error = ex.Message, field = ex.Field });
    }
});

api.MapPost("/export", (ExportRequest request, RecycleBinScanner scanner, CancellationToken ct) =>
{
    try
    {
        var snap = scanner.GetOrScanSnapshot();
        var matched = ItemQueryEngine.FilterAndSort(snap.Items, request.Filter, request.Sort);
        var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");

        if (string.Equals(request.Format, "json", StringComparison.OrdinalIgnoreCase))
        {
            return Results.Stream(
                stream => ItemQueryEngine.WriteJsonToStreamAsync(matched, stream, ct),
                contentType: "application/json; charset=utf-8",
                fileDownloadName: $"recycle_bin_export_{stamp}.json");
        }

        return Results.Stream(
            stream => ItemQueryEngine.WriteCsvToStreamAsync(matched, stream, ct),
            contentType: "text/csv; charset=utf-8",
            fileDownloadName: $"recycle_bin_export_{stamp}.csv");
    }
    catch (QueryValidationException ex)
    {
        return Results.BadRequest(new { error = ex.Message, field = ex.Field });
    }
});

// Item inspection, directory browsing, preview, disk usage measurement
api.MapGet("/items/{id}", (string id, RecycleBinScanner scanner) =>
{
    var snap = scanner.GetOrScanSnapshot();
    return snap.ItemsById.TryGetValue(id, out var item)
        ? Results.Ok(item)
        : Results.NotFound(new { error = "未找到该条目。" });
});

api.MapPost("/items/{id}/measure", (string id, RecycleBinOperations ops, ISidResolver sidResolver) =>
{
    try
    {
        return Results.Ok(ops.MeasureItemDiskUsage(id));
    }
    catch (KeyNotFoundException ex)
    {
        return Results.NotFound(new { error = ex.Message });
    }
    catch (Exception ex)
    {
        var reqElev = PermissionClassifier.RequiresElevation(ex, sidResolver.IsCurrentProcessAdministrator());
        var code = ex is UnauthorizedAccessException ? StatusCodes.Status403Forbidden : StatusCodes.Status400BadRequest;
        return Results.Json(new { error = ex.Message, requiresElevation = reqElev }, statusCode: code);
    }
});

api.MapGet("/items/{id}/browse", (string id, string? path, int? page, int? pageSize, RecycleBinOperations ops, ISidResolver sidResolver) =>
{
    try
    {
        var res = ops.BrowseDirectory(id, path, page ?? 1, pageSize ?? 200);
        return Results.Ok(res);
    }
    catch (KeyNotFoundException ex)
    {
        return Results.NotFound(new { error = ex.Message });
    }
    catch (Exception ex)
    {
        var reqElev = PermissionClassifier.RequiresElevation(ex, sidResolver.IsCurrentProcessAdministrator());
        var code = reqElev ? StatusCodes.Status403Forbidden : StatusCodes.Status400BadRequest;
        return Results.Json(new { error = ex.Message, requiresElevation = reqElev }, statusCode: code);
    }
});

api.MapGet("/items/{id}/preview", (string id, string? path, RecycleBinOperations ops, ISidResolver sidResolver) =>
{
    try
    {
        var res = ops.PreviewFile(id, path);
        return Results.Ok(res);
    }
    catch (KeyNotFoundException ex)
    {
        return Results.NotFound(new { error = ex.Message });
    }
    catch (Exception ex)
    {
        var reqElev = PermissionClassifier.RequiresElevation(ex, sidResolver.IsCurrentProcessAdministrator());
        var code = reqElev ? StatusCodes.Status403Forbidden : StatusCodes.Status400BadRequest;
        return Results.Json(new { error = ex.Message, requiresElevation = reqElev }, statusCode: code);
    }
});

api.MapGet("/items/{id}/raw-image", (string id, string? path, HttpContext http, RecycleBinOperations ops, ISidResolver sidResolver) =>
{
    try
    {
        var (longPath, mimeType) = ops.ResolveSafeImageStream(id, path);
        http.Response.Headers["X-Content-Type-Options"] = "nosniff";
        http.Response.Headers["Content-Security-Policy"] = "default-src 'none'; sandbox";
        http.Response.Headers["Cache-Control"] = "no-store";
        return Results.File(longPath, mimeType);
    }
    catch (KeyNotFoundException ex)
    {
        return Results.NotFound(new { error = ex.Message });
    }
    catch (Exception ex)
    {
        var reqElev = PermissionClassifier.RequiresElevation(ex, sidResolver.IsCurrentProcessAdministrator());
        var code = reqElev ? StatusCodes.Status403Forbidden : StatusCodes.Status400BadRequest;
        return Results.Json(new { error = ex.Message, requiresElevation = reqElev }, statusCode: code);
    }
});

// Batch operations
api.MapPost("/operations/restore/precheck", (RestorePrecheckRequest request, RecycleBinOperations ops) =>
{
    return Results.Ok(ops.PrecheckRestore(request));
});

api.MapPost("/operations/restore", (RestoreRequest request, RecycleBinOperations ops) =>
{
    return Results.Ok(ops.RestoreItems(request));
});

api.MapPost("/operations/extract", (ExtractRequest request, RecycleBinOperations ops, ISidResolver sidResolver) =>
{
    try
    {
        return Results.Ok(ops.ExtractItems(request));
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
    catch (Exception ex)
    {
        var reqElev = PermissionClassifier.RequiresElevation(ex, sidResolver.IsCurrentProcessAdministrator());
        var code = reqElev ? StatusCodes.Status403Forbidden : StatusCodes.Status400BadRequest;
        return Results.Json(new { error = ex.Message, requiresElevation = reqElev }, statusCode: code);
    }
});

api.MapPost("/operations/delete/summary", (DeleteSummaryRequest request, RecycleBinOperations ops) =>
{
    return Results.Ok(ops.GetDeleteSummary(request));
});

api.MapPost("/operations/delete", (DeleteRequest request, RecycleBinOperations ops) =>
{
    return Results.Ok(ops.PermanentDeleteItems(request));
});

// Presets CRUD
api.MapGet("/presets", (PresetStore store) => Results.Ok(store.GetAll()));

api.MapPost("/presets", (SavePresetRequest request, PresetStore store) =>
{
    try
    {
        var created = store.Create(request);
        return Results.Created($"/api/presets/{created.Id}", created);
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

api.MapPut("/presets/{id}", (string id, SavePresetRequest request, PresetStore store) =>
{
    try
    {
        var updated = store.Update(id, request);
        return updated is not null ? Results.Ok(updated) : Results.NotFound(new { error = "未找到可修改的自定义方案。" });
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

api.MapDelete("/presets/{id}", (string id, PresetStore store) =>
{
    return store.Delete(id)
        ? Results.NoContent()
        : Results.NotFound(new { error = "未找到可删除的自定义方案（内置方案不可删除）。" });
});

// Operation Audit Log endpoints
api.MapAuditEndpoints();

// SPA fallback for non-API routes
app.MapFallback(async context =>
{
    if (context.Request.Path.StartsWithSegments("/api"))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        await context.Response.WriteAsJsonAsync(new { error = "API 路由不存在。" });
        return;
    }

    var indexPath = Path.Combine(webRootPath, "index.html");
    if (File.Exists(indexPath))
    {
        context.Response.ContentType = "text/html; charset=utf-8";
        await context.Response.SendFileAsync(indexPath);
    }
    else
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        await context.Response.WriteAsync("Frontend assets not found in wwwroot. Run frontend build first.");
    }
});

var listenUrl = $"http://{cli.Host}:{effectivePort}";
var lifecycleCoord = app.Services.GetRequiredService<WorkerLifecycleCoordinator>();
var auditStoreSingleton = app.Services.GetRequiredService<IAuditLogStore>();
app.Lifetime.ApplicationStopping.Register(() =>
{
    try
    {
        auditStoreSingleton.Flush();
    }
    catch
    {
        // Best-effort flush on process stop
    }
});
app.Lifetime.ApplicationStarted.Register(() =>
{
    var modeLabel = lifecycleCoord.IsAdministrator ? "管理员权限" : "标准权限";
    Console.WriteLine($"RecycleBinManager 工作进程已启动 ({modeLabel}, Instance={lifecycleCoord.InstanceId}): {listenUrl}");
    if (!cli.NoOpen)
    {
        try
        {
            Process.Start(new ProcessStartInfo(listenUrl) { UseShellExecute = true });
        }
        catch
        {
            // Ignore browser launch errors in headless environments
        }
    }
});

app.Run();
return lifecycleCoord.DesiredExitCode;

static string ResolveWebRootPath()
{
    var candidates = new List<string>();

    var processDir = Path.GetDirectoryName(Environment.ProcessPath);
    if (!string.IsNullOrWhiteSpace(processDir))
        candidates.Add(Path.Combine(processDir, "wwwroot"));

    candidates.Add(Path.Combine(AppContext.BaseDirectory, "wwwroot"));
    candidates.Add(Path.Combine(Directory.GetCurrentDirectory(), "wwwroot"));

    foreach (var dir in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
    {
        if (Directory.Exists(dir) && File.Exists(Path.Combine(dir, "index.html")))
            return dir;
    }

    return candidates[0];
}

public partial class Program;
