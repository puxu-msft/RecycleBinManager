using RecycleBinManager.Server.Models;

namespace RecycleBinManager.Server.Services;

public static class AuditEndpoints
{
    public static RouteGroupBuilder MapAuditEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/audit", (
            string? operationType,
            string? status,
            string? search,
            DateTimeOffset? fromUtc,
            DateTimeOffset? toUtc,
            int? page,
            int? pageSize,
            IAuditLogStore auditStore) =>
        {
            var req = new AuditQueryRequest
            {
                OperationTypes = ParseEnumList<AuditOperationType>(operationType),
                Statuses = ParseEnumList<AuditRecordStatus>(status),
                Search = search,
                FromUtc = fromUtc,
                ToUtc = toUtc,
                Page = page ?? 1,
                PageSize = pageSize ?? 50
            };
            return Results.Ok(auditStore.Query(req));
        });

        api.MapPost("/audit/query", (AuditQueryRequest? request, IAuditLogStore auditStore) =>
        {
            return Results.Ok(auditStore.Query(request ?? new AuditQueryRequest()));
        });

        api.MapGet("/audit/{auditId}", (string auditId, string? search, IAuditLogStore auditStore) =>
        {
            var detail = auditStore.GetDetail(auditId, search);
            return detail is not null
                ? Results.Ok(detail)
                : Results.NotFound(new { error = "未找到对应的审计记录。" });
        });

        api.MapGet("/audit/{auditId}/export", async (
            string auditId,
            string? format,
            HttpContext http,
            IAuditLogStore auditStore,
            CancellationToken ct) =>
        {
            var fmt = string.IsNullOrWhiteSpace(format) ? "json" : format.Trim().ToLowerInvariant();
            if (fmt == "json")
            {
                var found = await auditStore.TryExportJsonToStreamAsync(
                    auditId,
                    () =>
                    {
                        http.Response.ContentType = "application/json; charset=utf-8";
                        http.Response.Headers.ContentDisposition = $"attachment; filename=\"audit_{auditId}.json\"";
                        return http.Response.Body;
                    },
                    ct);

                if (!found)
                {
                    http.Response.StatusCode = StatusCodes.Status404NotFound;
                    await http.Response.WriteAsJsonAsync(new { error = "未找到对应的审计记录。" }, ct);
                }
                return;
            }

            if (fmt == "csv")
            {
                var found = await auditStore.TryExportCsvToStreamAsync(
                    auditId,
                    () =>
                    {
                        http.Response.ContentType = "text/csv; charset=utf-8";
                        http.Response.Headers.ContentDisposition = $"attachment; filename=\"audit_{auditId}.csv\"";
                        return http.Response.Body;
                    },
                    ct);

                if (!found)
                {
                    http.Response.StatusCode = StatusCodes.Status404NotFound;
                    await http.Response.WriteAsJsonAsync(new { error = "未找到对应的审计记录。" }, ct);
                }
                return;
            }

            http.Response.StatusCode = StatusCodes.Status400BadRequest;
            await http.Response.WriteAsJsonAsync(new { error = "不支持的导出格式，仅支持 json 或 csv。" }, ct);
        });

        return api;
    }

    public static List<TEnum>? ParseEnumList<TEnum>(string? raw) where TEnum : struct, Enum
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var list = new List<TEnum>();
        foreach (var token in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Enum.TryParse<TEnum>(token.Replace("_", ""), ignoreCase: true, out var parsed))
            {
                list.Add(parsed);
            }
        }
        return list.Count > 0 ? list : null;
    }
}
