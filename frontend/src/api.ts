import type {
  AuditQueryRequest,
  AuditQueryResponse,
  AuditRecordDetailResponse,
  BatchOperationResponse,
  ConflictStrategy,
  DeleteSummaryResponse,
  DirectoryBrowseResponse,
  DiskUsageMeasureResponse,
  ElevateRestartResponse,
  ExtractMode,
  FilePreviewResponse,
  ItemFilter,
  ItemQueryRequest,
  ItemQueryResponse,
  OverviewResponse,
  PresetDefinition,
  RestorePrecheckResponse,
  SelectIdsResponse,
  SortCriterion,
  StatsResponse,
  SystemStatus
} from './types';

export class ApiError extends Error {
  field?: string;
  status: number;
  requiresElevation?: boolean;

  constructor(message: string, status: number, field?: string, requiresElevation?: boolean) {
    super(message);
    this.status = status;
    this.field = field;
    this.requiresElevation = requiresElevation;
  }
}

async function requestJson<T>(url: string, init?: RequestInit): Promise<T> {
  const res = await fetch(url, {
    ...init,
    headers: {
      'Content-Type': 'application/json',
      ...(init?.headers ?? {})
    }
  });

  if (!res.ok) {
    let msg = `请求失败 (${res.status})`;
    let field: string | undefined;
    let requiresElevation: boolean | undefined;
    try {
      const errBody = await res.json();
      if (errBody?.error) msg = errBody.error;
      else if (errBody?.message) msg = errBody.message;
      if (errBody?.field) field = errBody.field;
      if (typeof errBody?.requiresElevation === 'boolean') requiresElevation = errBody.requiresElevation;
    } catch {
      // ignore non-json error body
    }
    throw new ApiError(msg, res.status, field, requiresElevation);
  }

  if (res.status === 204) {
    return undefined as T;
  }

  return res.json() as Promise<T>;
}

export const api = {
  getSystemStatus: () => requestJson<SystemStatus>('/api/system/status'),

  requestElevateRestart: () =>
    requestJson<ElevateRestartResponse>('/api/system/elevate', { method: 'POST' }),

  getOverview: () => requestJson<OverviewResponse>('/api/overview'),

  refreshScan: (volume?: string) => {
    const q = volume ? `?volume=${encodeURIComponent(volume)}` : '';
    return requestJson<OverviewResponse>(`/api/scan/refresh${q}`, { method: 'POST' });
  },

  queryItems: (req: ItemQueryRequest) =>
    requestJson<ItemQueryResponse>('/api/items/query', {
      method: 'POST',
      body: JSON.stringify(req)
    }),

  selectAllIds: (filter?: ItemFilter, sort?: SortCriterion[]) =>
    requestJson<SelectIdsResponse>('/api/items/select-ids', {
      method: 'POST',
      body: JSON.stringify({ filter, sort })
    }),

  getFilteredStats: (filter?: ItemFilter) =>
    requestJson<StatsResponse>('/api/stats', {
      method: 'POST',
      body: JSON.stringify({ filter })
    }),

  measureDiskUsage: (itemId: string) =>
    requestJson<DiskUsageMeasureResponse>(`/api/items/${encodeURIComponent(itemId)}/measure`, {
      method: 'POST'
    }),

  browseDirectory: (itemId: string, path = '', page = 1, pageSize = 200) => {
    const params = new URLSearchParams();
    if (path) params.set('path', path);
    params.set('page', String(page));
    params.set('pageSize', String(pageSize));
    return requestJson<DirectoryBrowseResponse>(
      `/api/items/${encodeURIComponent(itemId)}/browse?${params.toString()}`
    );
  },

  previewFile: (itemId: string, path = '') => {
    const q = path ? `?path=${encodeURIComponent(path)}` : '';
    return requestJson<FilePreviewResponse>(`/api/items/${encodeURIComponent(itemId)}/preview${q}`);
  },

  precheckRestore: (itemIds: string[]) =>
    requestJson<RestorePrecheckResponse>('/api/operations/restore/precheck', {
      method: 'POST',
      body: JSON.stringify({ itemIds })
    }),

  restoreItems: (itemIds: string[], conflictStrategy: ConflictStrategy) =>
    requestJson<BatchOperationResponse>('/api/operations/restore', {
      method: 'POST',
      body: JSON.stringify({ itemIds, conflictStrategy })
    }),

  extractItems: (
    itemIds: string[],
    targetDirectory: string,
    mode: ExtractMode,
    conflictStrategy: ConflictStrategy,
    deleteAfterExtract: boolean
  ) =>
    requestJson<BatchOperationResponse>('/api/operations/extract', {
      method: 'POST',
      body: JSON.stringify({ itemIds, targetDirectory, mode, conflictStrategy, deleteAfterExtract })
    }),

  getDeleteSummary: (itemIds: string[]) =>
    requestJson<DeleteSummaryResponse>('/api/operations/delete/summary', {
      method: 'POST',
      body: JSON.stringify({ itemIds })
    }),

  deleteItems: (itemIds: string[]) =>
    requestJson<BatchOperationResponse>('/api/operations/delete', {
      method: 'POST',
      body: JSON.stringify({ itemIds })
    }),

  getPresets: () => requestJson<PresetDefinition[]>('/api/presets'),

  createPreset: (name: string, description: string, filter: ItemFilter, sort: SortCriterion[]) =>
    requestJson<PresetDefinition>('/api/presets', {
      method: 'POST',
      body: JSON.stringify({ name, description, filter, sort })
    }),

  updatePreset: (id: string, name: string, description: string, filter: ItemFilter, sort: SortCriterion[]) =>
    requestJson<PresetDefinition>(`/api/presets/${encodeURIComponent(id)}`, {
      method: 'PUT',
      body: JSON.stringify({ name, description, filter, sort })
    }),

  deletePreset: (id: string) =>
    requestJson<void>(`/api/presets/${encodeURIComponent(id)}`, {
      method: 'DELETE'
    }),

  exportItems: async (format: 'csv' | 'json', filter?: ItemFilter, sort?: SortCriterion[]) => {
    const res = await fetch('/api/export', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ format, filter, sort })
    });
    if (!res.ok) {
      const body = await res.json().catch(() => ({}));
      throw new ApiError(body.error ?? `导出失败 (${res.status})`, res.status);
    }
    const blob = await res.blob();
    const disposition = res.headers.get('Content-Disposition') ?? '';
    const match = disposition.match(/filename\*?=(?:UTF-8'')?"?([^";]+)"?/i);
    const filename = match ? decodeURIComponent(match[1]) : `recycle_bin_export.${format}`;

    const url = URL.createObjectURL(blob);
    const a = document.createElement('a');
    a.href = url;
    a.download = filename;
    document.body.appendChild(a);
    a.click();
    a.remove();
    URL.revokeObjectURL(url);
  },

  queryAuditLogs: (req: AuditQueryRequest) =>
    requestJson<AuditQueryResponse>('/api/audit/query', {
      method: 'POST',
      body: JSON.stringify(req)
    }),

  getAuditDetail: (auditId: string, search?: string) => {
    const q = search?.trim() ? `?search=${encodeURIComponent(search.trim())}` : '';
    return requestJson<AuditRecordDetailResponse>(`/api/audit/${encodeURIComponent(auditId)}${q}`);
  },

  exportAuditRecord: async (auditId: string, format: 'json' | 'csv') => {
    const res = await fetch(
      `/api/audit/${encodeURIComponent(auditId)}/export?format=${encodeURIComponent(format)}`
    );
    if (!res.ok) {
      const body = await res.json().catch(() => ({}));
      throw new ApiError(body.error ?? `导出审计记录失败 (${res.status})`, res.status);
    }
    const blob = await res.blob();
    const disposition = res.headers.get('Content-Disposition') ?? '';
    const match = disposition.match(/filename\*?=(?:UTF-8'')?"?([^";]+)"?/i);
    const filename = match ? decodeURIComponent(match[1]) : `audit_${auditId}.${format}`;

    const url = URL.createObjectURL(blob);
    const a = document.createElement('a');
    a.href = url;
    a.download = filename;
    document.body.appendChild(a);
    a.click();
    a.remove();
    URL.revokeObjectURL(url);
  }
};
