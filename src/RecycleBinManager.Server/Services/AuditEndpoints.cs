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

        api.MapGet("/audit/{auditId}/export", (string auditId, string? format, IAuditLogStore auditStore) =>
        {
            var fmt = string.IsNullOrWhiteSpace(format) ? "json" : format.Trim().ToLowerInvariant();
            if (fmt == "json")
            {
                var bytes = auditStore.ExportJson(auditId);
                return bytes is not null
                    ? Results.File(bytes, "application/json; charset=utf-8", $"audit_{auditId}.json")
                    : Results.NotFound(new { error = "未找到对应的审计记录。" });
            }

            if (fmt == "csv")
            {
                var bytes = auditStore.ExportCsv(auditId);
                return bytes is not null
                    ? Results.File(bytes, "text/csv; charset=utf-8", $"audit_{auditId}.csv")
                    : Results.NotFound(new { error = "未找到对应的审计记录。" });
            }

            return Results.BadRequest(new { error = "不支持的导出格式，仅支持 json 或 csv。" });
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
