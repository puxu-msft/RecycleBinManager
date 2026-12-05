import { useCallback, useEffect, useState } from 'react';
import { AlertTriangle, CheckCircle2, RefreshCw, ShieldAlert, ShieldPlus, X, XCircle } from 'lucide-react';
import { ApiError, api, isAbortError } from '../api';
import type {
  BatchOperationResponse,
  ConflictStrategy,
  DeleteSummaryResponse,
  ExtractMode,
  ItemFilter,
  PresetDefinition,
  RestorePrecheckResponse,
  SortCriterion,
  StatsResponse,
  SystemStatus
} from '../types';
import { formatBytes } from '../utils/format';

function BatchResultView({
  result,
  canElevateRestart,
  onRequestElevate
}: {
  result: BatchOperationResponse;
  canElevateRestart?: boolean;
  onRequestElevate?: () => void;
}) {
  return (
    <>
      {result.requiresElevation && (
        <div className="elevation-inline-alert">
          <div style={{ display: 'flex', alignItems: 'center', gap: 8 }}>
            <ShieldAlert size={16} color="#fbbf24" style={{ flexShrink: 0 }} />
            <span>
              部分条目因<strong>当前标准权限被系统拒绝访问</strong>（如受保护目录或系统/其他用户文件）。建议以管理员身份重启后重试。
            </span>
          </div>
          {canElevateRestart && onRequestElevate && (
            <button className="btn btn-sm btn-amber" onClick={onRequestElevate} style={{ flexShrink: 0 }}>
              <ShieldPlus size={13} />
              以管理员身份重启
            </button>
          )}
        </div>
      )}

      <div className="summary-grid">
        <div className="summary-box">
          <div className="summary-box-label">请求总数</div>
          <div className="summary-box-val">{result.totalRequested}</div>
        </div>
        <div className="summary-box">
          <div className="summary-box-label">成功</div>
          <div className="summary-box-val" style={{ color: '#4ade80' }}>
            {result.succeededCount}
          </div>
        </div>
        <div className="summary-box">
          <div className="summary-box-label">跳过</div>
          <div className="summary-box-val" style={{ color: '#fbbf24' }}>
            {result.skippedCount}
          </div>
        </div>
        <div className="summary-box">
          <div className="summary-box-label">失败</div>
          <div className="summary-box-val" style={{ color: '#f87171' }}>
            {result.failedCount}
          </div>
        </div>
      </div>

      <div className="result-list">
        {result.results.map((r) => (
          <div key={r.itemId} className="result-row">
            <div style={{ minWidth: 0 }}>
              <div style={{ fontWeight: 600, overflow: 'hidden', textOverflow: 'ellipsis', display: 'flex', alignItems: 'center', gap: 6 }}>
                <span>{r.originalName || r.itemId}</span>
                {r.requiresElevation && (
                  <span className="badge badge-orphan_i">需管理员权限</span>
                )}
              </div>
              <div style={{ fontSize: 11, color: 'var(--text-secondary)', wordBreak: 'break-all' }}>
                {r.message}
              </div>
            </div>
            <span
              className="badge"
              style={{
                flexShrink: 0,
                background:
                  r.status === 'succeeded'
                    ? 'var(--green-soft)'
                    : r.status === 'skipped'
                    ? 'var(--amber-soft)'
                    : 'var(--red-soft)',
                color:
                  r.status === 'succeeded'
                    ? '#4ade80'
                    : r.status === 'skipped'
                    ? '#fbbf24'
                    : '#f87171'
              }}
            >
              {r.status === 'succeeded' ? '成功' : r.status === 'skipped' ? '跳过' : '失败'}
            </span>
          </div>
        ))}
      </div>
    </>
  );
}

/* 1. Restore Modal */
export function RestoreModal({
  itemIds,
  canElevateRestart,
  onRequestElevate,
  onClose,
  onCompleted
}: {
  itemIds: string[];
  canElevateRestart: boolean;
  onRequestElevate: () => void;
  onClose: () => void;
  onCompleted: () => void;
}) {
  const [precheck, setPrecheck] = useState<RestorePrecheckResponse | null>(null);
  const [strategy, setStrategy] = useState<ConflictStrategy>('skip');
  const [loading, setLoading] = useState(true);
  const [running, setRunning] = useState(false);
  const [result, setResult] = useState<BatchOperationResponse | null>(null);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    const controller = new AbortController();
    api
      .precheckRestore(itemIds, controller.signal)
      .then((res) => {
        if (!controller.signal.aborted) setPrecheck(res);
      })
      .catch((e) => {
        if (!controller.signal.aborted && !isAbortError(e)) {
          setError(e instanceof Error ? e.message : '预检失败');
        }
      })
      .finally(() => {
        if (!controller.signal.aborted) setLoading(false);
      });
    return () => controller.abort();
  }, [itemIds]);

  const handleRun = async () => {
    setRunning(true);
    setError(null);
    try {
      const res = await api.restoreItems(itemIds, strategy);
      setResult(res);
      onCompleted();
    } catch (e) {
      setError(e instanceof Error ? e.message : '执行还原失败');
    } finally {
      setRunning(false);
    }
  };

  return (
    <div className="modal-backdrop">
      <div className="modal-card">
        <div className="modal-header">
          <span>批量还原到原路径 ({itemIds.length} 项)</span>
          <button className="btn-icon" onClick={onClose}>
            <X size={16} />
          </button>
        </div>
        <div className="modal-body">
          {error && <div className="error-banner">{error}</div>}
          {loading ? (
            <div style={{ color: 'var(--text-secondary)' }}>正在执行目标冲突与父目录预检...</div>
          ) : result ? (
            <BatchResultView
              result={result}
              canElevateRestart={canElevateRestart}
              onRequestElevate={onRequestElevate}
            />
          ) : precheck ? (
            <>
              <div className="summary-grid">
                <div className="summary-box">
                  <div className="summary-box-label">可还原</div>
                  <div className="summary-box-val" style={{ color: '#4ade80' }}>
                    {precheck.restorableCount}
                  </div>
                </div>
                <div className="summary-box">
                  <div className="summary-box-label">目标已存在冲突</div>
                  <div className="summary-box-val" style={{ color: '#fbbf24' }}>
                    {precheck.conflictCount}
                  </div>
                </div>
                <div className="summary-box">
                  <div className="summary-box-label">父目录将自动创建</div>
                  <div className="summary-box-val" style={{ color: '#60a5fa' }}>
                    {precheck.missingParentCount}
                  </div>
                </div>
                <div className="summary-box">
                  <div className="summary-box-label">不可原位还原</div>
                  <div className="summary-box-val" style={{ color: '#f87171' }}>
                    {precheck.unrestorableCount}
                  </div>
                </div>
              </div>

              <div>
                <div style={{ fontWeight: 600, marginBottom: 6 }}>目标已存在时的冲突策略</div>
                <div style={{ display: 'flex', gap: 10, flexWrap: 'wrap' }}>
                  {(
                    [
                      ['skip', '跳过冲突项（最安全）'],
                      ['rename', '自动编号重命名，如 name (1).ext'],
                      ['overwrite', '覆盖目标路径已有文件/目录']
                    ] as const
                  ).map(([val, lbl]) => (
                    <label key={val} style={{ display: 'inline-flex', alignItems: 'center', gap: 6, cursor: 'pointer' }}>
                      <input
                        type="radio"
                        checked={strategy === val}
                        onChange={() => setStrategy(val)}
                      />
                      <span>{lbl}</span>
                    </label>
                  ))}
                </div>
              </div>

              <div className="result-list">
                {precheck.items.map((it) => (
                  <div key={it.itemId} className="result-row">
                    <div style={{ minWidth: 0 }}>
                      <div style={{ fontWeight: 600 }}>{it.originalName || it.itemId}</div>
                      <div className="mono" style={{ fontSize: 11, color: 'var(--text-secondary)', wordBreak: 'break-all' }}>
                        {it.originalPath || '(无原始路径)'}
                      </div>
                      {it.reason && (
                        <div style={{ fontSize: 11, color: it.canRestore ? '#fbbf24' : '#f87171' }}>
                          {it.reason}
                        </div>
                      )}
                    </div>
                    {it.canRestore ? (
                      <CheckCircle2 size={15} color={it.targetExists ? '#fbbf24' : '#4ade80'} style={{ flexShrink: 0 }} />
                    ) : (
                      <XCircle size={15} color="#f87171" style={{ flexShrink: 0 }} />
                    )}
                  </div>
                ))}
              </div>
            </>
          ) : null}
        </div>
        <div className="modal-footer">
          <button className="btn" onClick={onClose}>
            {result ? '关闭' : '取消'}
          </button>
          {!result && precheck && (
            <button
              className="btn btn-primary"
              disabled={running || precheck.restorableCount === 0}
              onClick={handleRun}
            >
              {running ? '正在还原...' : `确认还原 (${precheck.restorableCount} 项)`}
            </button>
          )}
        </div>
      </div>
    </div>
  );
}

/* 2. Extract Modal */
export function ExtractModal({
  itemIds,
  canElevateRestart,
  onRequestElevate,
  onClose,
  onCompleted
}: {
  itemIds: string[];
  canElevateRestart: boolean;
  onRequestElevate: () => void;
  onClose: () => void;
  onCompleted: () => void;
}) {
  const [targetDir, setTargetDir] = useState('C:\\RecycleBin_Extracted');
  const [mode, setMode] = useState<ExtractMode>('preserve_structure');
  const [strategy, setStrategy] = useState<ConflictStrategy>('rename');
  const [deleteAfter, setDeleteAfter] = useState(false);
  const [running, setRunning] = useState(false);
  const [result, setResult] = useState<BatchOperationResponse | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [errorNeedsElevation, setErrorNeedsElevation] = useState(false);

  const handleRun = async () => {
    setRunning(true);
    setError(null);
    setErrorNeedsElevation(false);
    try {
      const res = await api.extractItems(itemIds, targetDir.trim(), mode, strategy, deleteAfter);
      setResult(res);
      onCompleted();
    } catch (e) {
      setError(e instanceof Error ? e.message : '提取失败');
      setErrorNeedsElevation(e instanceof ApiError && Boolean(e.requiresElevation));
    } finally {
      setRunning(false);
    }
  };

  return (
    <div className="modal-backdrop">
      <div className="modal-card">
        <div className="modal-header">
          <span>批量提取 / 还原到指定目录 ({itemIds.length} 项)</span>
          <button className="btn-icon" onClick={onClose}>
            <X size={16} />
          </button>
        </div>
        <div className="modal-body">
          {error && (
            <div className="error-banner" style={{ justifyContent: 'space-between' }}>
              <span>{error}</span>
              {errorNeedsElevation && canElevateRestart && (
                <button className="btn btn-sm btn-amber" onClick={onRequestElevate}>
                  <ShieldPlus size={12} />
                  以管理员身份重启
                </button>
              )}
            </div>
          )}
          {result ? (
            <BatchResultView
              result={result}
              canElevateRestart={canElevateRestart}
              onRequestElevate={onRequestElevate}
            />
          ) : (
            <>
              <div>
                <div style={{ fontWeight: 600, marginBottom: 4 }}>目标目录绝对路径（不存在将自动创建）</div>
                <input
                  className="input mono"
                  style={{ width: '100%' }}
                  value={targetDir}
                  onChange={(e) => setTargetDir(e.target.value)}
                  placeholder="例如 D:\RecoveredFiles"
                />
              </div>

              <div>
                <div style={{ fontWeight: 600, marginBottom: 4 }}>目录输出结构</div>
                <div style={{ display: 'flex', gap: 14 }}>
                  <label style={{ display: 'inline-flex', alignItems: 'center', gap: 6, cursor: 'pointer' }}>
                    <input
                      type="radio"
                      checked={mode === 'preserve_structure'}
                      onChange={() => setMode('preserve_structure')}
                    />
                    <span>保留原始相对路径结构</span>
                  </label>
                  <label style={{ display: 'inline-flex', alignItems: 'center', gap: 6, cursor: 'pointer' }}>
                    <input type="radio" checked={mode === 'flat'} onChange={() => setMode('flat')} />
                    <span>扁平输出到同一目录</span>
                  </label>
                </div>
              </div>

              <div>
                <div style={{ fontWeight: 600, marginBottom: 4 }}>同名文件冲突策略</div>
                <div style={{ display: 'flex', gap: 14 }}>
                  {(
                    [
                      ['rename', '自动编号重命名'],
                      ['skip', '跳过'],
                      ['overwrite', '覆盖']
                    ] as const
                  ).map(([val, lbl]) => (
                    <label key={val} style={{ display: 'inline-flex', alignItems: 'center', gap: 6, cursor: 'pointer' }}>
                      <input type="radio" checked={strategy === val} onChange={() => setStrategy(val)} />
                      <span>{lbl}</span>
                    </label>
                  ))}
                </div>
              </div>

              <label
                style={{
                  display: 'flex',
                  alignItems: 'center',
                  gap: 8,
                  padding: '8px 10px',
                  borderRadius: 6,
                  background: 'var(--bg-elevated)',
                  border: '1px solid var(--border)',
                  cursor: 'pointer'
                }}
              >
                <input
                  type="checkbox"
                  checked={deleteAfter}
                  onChange={(e) => setDeleteAfter(e.target.checked)}
                />
                <span>提取成功后同时从回收站删除原条目（默认保留回收站条目）</span>
              </label>
            </>
          )}
        </div>
        <div className="modal-footer">
          <button className="btn" onClick={onClose}>
            {result ? '关闭' : '取消'}
          </button>
          {!result && (
            <button
              className="btn btn-primary"
              disabled={running || !targetDir.trim()}
              onClick={handleRun}
            >
              {running ? '正在提取...' : '开始提取'}
            </button>
          )}
        </div>
      </div>
    </div>
  );
}

/* 3. Permanent Delete Modal */
export function PermanentDeleteModal({
  itemIds,
  canElevateRestart,
  onRequestElevate,
  onClose,
  onCompleted
}: {
  itemIds: string[];
  canElevateRestart: boolean;
  onRequestElevate: () => void;
  onClose: () => void;
  onCompleted: () => void;
}) {
  const [summary, setSummary] = useState<DeleteSummaryResponse | null>(null);
  const [loading, setLoading] = useState(true);
  const [running, setRunning] = useState(false);
  const [result, setResult] = useState<BatchOperationResponse | null>(null);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    const controller = new AbortController();
    api
      .getDeleteSummary(itemIds, controller.signal)
      .then((res) => {
        if (!controller.signal.aborted) setSummary(res);
      })
      .catch((e) => {
        if (!controller.signal.aborted && !isAbortError(e)) {
          setError(e instanceof Error ? e.message : '加载删除摘要失败');
        }
      })
      .finally(() => {
        if (!controller.signal.aborted) setLoading(false);
      });
    return () => controller.abort();
  }, [itemIds]);

  const handleDelete = async () => {
    setRunning(true);
    setError(null);
    try {
      const res = await api.deleteItems(itemIds);
      setResult(res);
      onCompleted();
    } catch (e) {
      setError(e instanceof Error ? e.message : '永久删除失败');
    } finally {
      setRunning(false);
    }
  };

  return (
    <div className="modal-backdrop">
      <div className="modal-card">
        <div className="modal-header" style={{ color: '#fca5a5' }}>
          <span style={{ display: 'inline-flex', alignItems: 'center', gap: 6 }}>
            <AlertTriangle size={16} />
            确认永久删除回收站条目
          </span>
          <button className="btn-icon" onClick={onClose}>
            <X size={16} />
          </button>
        </div>
        <div className="modal-body">
          {error && <div className="error-banner">{error}</div>}
          {loading ? (
            <div style={{ color: 'var(--text-secondary)' }}>正在统计受影响条目...</div>
          ) : result ? (
            <BatchResultView
              result={result}
              canElevateRestart={canElevateRestart}
              onRequestElevate={onRequestElevate}
            />
          ) : summary ? (
            <>
              <div className="error-banner">
                <AlertTriangle size={15} />
                <span>
                  此操作将彻底从磁盘移除选中项对应的 <code>$R</code> 与 <code>$I</code> 文件，不可撤销！删除目录时已内置重解析点/符号链接防穿透保护。
                </span>
              </div>

              <div className="summary-grid">
                <div className="summary-box">
                  <div className="summary-box-label">受影响条目</div>
                  <div className="summary-box-val">{summary.totalCount}</div>
                </div>
                <div className="summary-box">
                  <div className="summary-box-label">预计释放空间</div>
                  <div className="summary-box-val">{formatBytes(summary.totalSizeBytes)}</div>
                </div>
                <div className="summary-box">
                  <div className="summary-box-label">包含目录</div>
                  <div className="summary-box-val">{summary.directoryCount}</div>
                </div>
                <div className="summary-box">
                  <div className="summary-box-label">孤立/异常项</div>
                  <div className="summary-box-val">{summary.orphanCount}</div>
                </div>
              </div>

              <div>
                <div style={{ fontWeight: 600, marginBottom: 6 }}>按卷分布摘要</div>
                <div className="result-list">
                  {summary.byVolume.map((b) => (
                    <div key={b.key} className="result-row">
                      <span className="mono">
                        {b.label} <span className="fs-tag">{b.subLabel}</span>
                      </span>
                      <span className="mono">
                        {b.count} 项 · {formatBytes(b.sizeBytes)}
                      </span>
                    </div>
                  ))}
                </div>
              </div>
            </>
          ) : null}
        </div>
        <div className="modal-footer">
          <button className="btn" onClick={onClose}>
            {result ? '关闭' : '取消'}
          </button>
          {!result && summary && (
            <button
              className="btn btn-danger"
              disabled={running || summary.totalCount === 0}
              onClick={handleDelete}
            >
              {running ? '正在永久删除...' : `确认永久删除 (${summary.totalCount} 项)`}
            </button>
          )}
        </div>
      </div>
    </div>
  );
}

/* 4. Orphan / Corrupted Cleanup Modal */
export function OrphanCleanupModal({
  stats,
  canElevateRestart,
  onRequestElevate,
  onClose,
  onCompleted,
  onExtractOrphanR
}: {
  stats: StatsResponse;
  canElevateRestart: boolean;
  onRequestElevate: () => void;
  onClose: () => void;
  onCompleted: () => void;
  onExtractOrphanR: (ids: string[]) => void;
}) {
  const [cleanOrphanI, setCleanOrphanI] = useState(stats.orphanICount > 0);
  const [cleanOrphanR, setCleanOrphanR] = useState(false);
  const [cleanCorrupted, setCleanCorrupted] = useState(stats.corruptedICount > 0);
  const [running, setRunning] = useState(false);
  const [result, setResult] = useState<BatchOperationResponse | null>(null);
  const [error, setError] = useState<string | null>(null);

  const selectedStatuses: string[] = [];
  if (cleanOrphanI) selectedStatuses.push('orphan_i');
  if (cleanOrphanR) selectedStatuses.push('orphan_r');
  if (cleanCorrupted) selectedStatuses.push('corrupted_i');

  const handleCleanup = async () => {
    if (selectedStatuses.length === 0) return;
    setRunning(true);
    setError(null);
    try {
      const sel = await api.selectAllIds({ healthStatuses: selectedStatuses });
      if (sel.ids.length === 0) {
        setError('没有符合条件的异常条目。');
        return;
      }
      const res = await api.deleteItems(sel.ids);
      setResult(res);
      onCompleted();
    } catch (e) {
      setError(e instanceof Error ? e.message : '清理失败');
    } finally {
      setRunning(false);
    }
  };

  const handleExtractOrphanRFirst = async () => {
    try {
      const sel = await api.selectAllIds({ healthStatuses: ['orphan_r'] });
      if (sel.ids.length > 0) {
        onClose();
        onExtractOrphanR(sel.ids);
      }
    } catch (e) {
      setError(e instanceof Error ? e.message : '获取孤立 $R 列表失败');
    }
  };

  return (
    <div className="modal-backdrop">
      <div className="modal-card">
        <div className="modal-header">
          <span>孤立项与损坏元数据快捷清理</span>
          <button className="btn-icon" onClick={onClose}>
            <X size={16} />
          </button>
        </div>
        <div className="modal-body">
          {error && <div className="error-banner">{error}</div>}
          {result ? (
            <BatchResultView
              result={result}
              canElevateRestart={canElevateRestart}
              onRequestElevate={onRequestElevate}
            />
          ) : (
            <>
              <div style={{ color: 'var(--text-secondary)', fontSize: 12 }}>
                选择要清理的异常类型。注意：<code>orphan_r</code> 包含真实数据文件但缺失 <code>$I</code> 路径信息，建议先提取备份再清理。
              </div>

              <label className="sidebar-item" style={{ flexDirection: 'row', alignItems: 'center', justifyContent: 'space-between' }}>
                <span style={{ display: 'inline-flex', alignItems: 'center', gap: 8 }}>
                  <input
                    type="checkbox"
                    checked={cleanOrphanI}
                    disabled={stats.orphanICount === 0}
                    onChange={(e) => setCleanOrphanI(e.target.checked)}
                  />
                  <span>
                    <strong>孤立 $I (orphan_i)</strong> — 仅有元数据，无对应 $R 数据文件
                  </span>
                </span>
                <span className="badge badge-orphan_i">{stats.orphanICount} 项</span>
              </label>

              <div className="sidebar-item" style={{ gap: 6 }}>
                <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between' }}>
                  <label style={{ display: 'inline-flex', alignItems: 'center', gap: 8, cursor: 'pointer' }}>
                    <input
                      type="checkbox"
                      checked={cleanOrphanR}
                      disabled={stats.orphanRCount === 0}
                      onChange={(e) => setCleanOrphanR(e.target.checked)}
                    />
                    <span>
                      <strong>孤立 $R (orphan_r)</strong> — 仅有数据文件，缺失 $I 元数据
                    </span>
                  </label>
                  <span className="badge badge-orphan_r">{stats.orphanRCount} 项</span>
                </div>
                {stats.orphanRCount > 0 && (
                  <div style={{ paddingLeft: 22 }}>
                    <button className="btn btn-sm" onClick={handleExtractOrphanRFirst}>
                      先将全部 {stats.orphanRCount} 个孤立 $R 提取到指定目录
                    </button>
                  </div>
                )}
              </div>

              <label className="sidebar-item" style={{ flexDirection: 'row', alignItems: 'center', justifyContent: 'space-between' }}>
                <span style={{ display: 'inline-flex', alignItems: 'center', gap: 8 }}>
                  <input
                    type="checkbox"
                    checked={cleanCorrupted}
                    disabled={stats.corruptedICount === 0}
                    onChange={(e) => setCleanCorrupted(e.target.checked)}
                  />
                  <span>
                    <strong>损坏 $I (corrupted_i)</strong> — 元数据头或长度损坏无法解析
                  </span>
                </span>
                <span className="badge badge-corrupted_i">{stats.corruptedICount} 项</span>
              </label>
            </>
          )}
        </div>
        <div className="modal-footer">
          <button className="btn" onClick={onClose}>
            {result ? '关闭' : '取消'}
          </button>
          {!result && (
            <button
              className="btn btn-danger"
              disabled={running || selectedStatuses.length === 0}
              onClick={handleCleanup}
            >
              {running ? '清理中...' : '确认永久清理选中类型'}
            </button>
          )}
        </div>
      </div>
    </div>
  );
}

/* 5. Save / Edit Preset Modal */
export function PresetModal({
  editingPreset,
  currentFilter,
  currentSort,
  onClose,
  onSaved
}: {
  editingPreset: PresetDefinition | null;
  currentFilter: ItemFilter;
  currentSort: SortCriterion[];
  onClose: () => void;
  onSaved: (preset: PresetDefinition) => void;
}) {
  const [name, setName] = useState(editingPreset?.name ?? '');
  const [description, setDescription] = useState(editingPreset?.description ?? '');
  const [useCurrentQuery, setUseCurrentQuery] = useState(!editingPreset);
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const handleSave = async () => {
    if (!name.trim()) {
      setError('请输入方案名称。');
      return;
    }
    setSaving(true);
    setError(null);
    try {
      const f = useCurrentQuery || !editingPreset ? currentFilter : editingPreset.filter;
      const s = useCurrentQuery || !editingPreset ? currentSort : editingPreset.sort;
      const saved = editingPreset
        ? await api.updatePreset(editingPreset.id, name.trim(), description.trim(), f, s)
        : await api.createPreset(name.trim(), description.trim(), f, s);
      onSaved(saved);
    } catch (e) {
      setError(e instanceof Error ? e.message : '保存方案失败');
    } finally {
      setSaving(false);
    }
  };

  return (
    <div className="modal-backdrop">
      <div className="modal-card" style={{ width: 460 }}>
        <div className="modal-header">
          <span>{editingPreset ? '编辑自定义方案' : '保存当前筛选与排序方案'}</span>
          <button className="btn-icon" onClick={onClose}>
            <X size={16} />
          </button>
        </div>
        <div className="modal-body">
          {error && <div className="error-banner">{error}</div>}
          <div>
            <div style={{ fontWeight: 600, marginBottom: 4 }}>方案名称</div>
            <input
              className="input"
              style={{ width: '100%' }}
              value={name}
              onChange={(e) => setName(e.target.value)}
              placeholder="例如：D盘大日志清理方案"
              autoFocus
            />
          </div>
          <div>
            <div style={{ fontWeight: 600, marginBottom: 4 }}>说明（可选）</div>
            <input
              className="input"
              style={{ width: '100%' }}
              value={description}
              onChange={(e) => setDescription(e.target.value)}
              placeholder="简短描述此方案的用途"
            />
          </div>
          {editingPreset && (
            <label style={{ display: 'inline-flex', alignItems: 'center', gap: 8, cursor: 'pointer' }}>
              <input
                type="checkbox"
                checked={useCurrentQuery}
                onChange={(e) => setUseCurrentQuery(e.target.checked)}
              />
              <span>同时用当前界面的筛选与多级排序条件覆盖该方案</span>
            </label>
          )}
        </div>
        <div className="modal-footer">
          <button className="btn" onClick={onClose}>
            取消
          </button>
          <button className="btn btn-primary" disabled={saving} onClick={handleSave}>
            {saving ? '保存中...' : '保存方案'}
          </button>
        </div>
      </div>
    </div>
  );
}

/* 6. Shortcuts Help Modal */
export function ShortcutsModal({ onClose }: { onClose: () => void }) {
  const rows = [
    ['/', '快速聚焦搜索 / 正则输入框'],
    ['Shift + 点击行/勾选框', '范围连续多选条目'],
    ['Shift + 点击表头', '在现有排序基础上追加次级排序字段'],
    ['Ctrl + A', '全选当前页所有条目（非输入框聚焦时）'],
    ['Delete', '对当前已选条目打开永久删除确认对话框'],
    ['Esc', '关闭弹窗、关闭详情抽屉或清空已选项'],
    ['F5', '触发全量重新扫描本机所有卷的 $Recycle.Bin']
  ];

  return (
    <div className="modal-backdrop" onClick={onClose}>
      <div className="modal-card" style={{ width: 460 }} onClick={(e) => e.stopPropagation()}>
        <div className="modal-header">
          <span>键盘快捷键</span>
          <button className="btn-icon" onClick={onClose}>
            <X size={16} />
          </button>
        </div>
        <div className="modal-body">
          <table className="kv-table">
            <tbody>
              {rows.map(([k, desc]) => (
                <tr key={k}>
                  <td className="mono" style={{ width: 165, color: '#93c5fd', fontWeight: 600 }}>
                    {k}
                  </td>
                  <td className="kv-val">{desc}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
        <div className="modal-footer">
          <button className="btn btn-primary" onClick={onClose}>
            知道了
          </button>
        </div>
      </div>
    </div>
  );
}

function abortableSleep(ms: number, signal: AbortSignal): Promise<void> {
  return new Promise((resolve) => {
    if (signal.aborted) {
      resolve();
      return;
    }
    const onAbort = () => {
      window.clearTimeout(timer);
      resolve();
    };
    const timer = window.setTimeout(() => {
      signal.removeEventListener('abort', onAbort);
      resolve();
    }, ms);
    signal.addEventListener('abort', onAbort, { once: true });
  });
}

/* 7. Elevation & Seamless Reconnect Modal */
export function ElevationReconnectModal({
  previousInstanceId,
  onReconnected,
  onClose
}: {
  previousInstanceId: string;
  onReconnected: (status: SystemStatus) => void;
  onClose: () => void;
}) {
  const [phase, setPhase] = useState<'requesting' | 'polling' | 'timeout' | 'error'>('requesting');
  const [message, setMessage] = useState('正在通知命令行 Wrapper 触发管理员提权重启...');
  const [elapsedSec, setElapsedSec] = useState(0);
  const [pollRun, setPollRun] = useState(0);

  const startPolling = useCallback(
    (expectedOldId: string, controller: AbortController) => {
      setPhase('polling');
      setElapsedSec(0);
      setMessage('请在弹出的 Windows UAC 窗口中点击「是」确认授权。命令行 Wrapper 将在同一端口无缝重启服务...');

      const startedAt = Date.now();
      const timeoutMs = 45_000;
      const { signal } = controller;

      const tickTimer = window.setInterval(() => {
        if (!signal.aborted) {
          setElapsedSec(Math.floor((Date.now() - startedAt) / 1000));
        }
      }, 1000);

      const pollLoop = async () => {
        try {
          // Give old worker a brief moment to close its listener before polling
          await abortableSleep(450, signal);

          while (!signal.aborted) {
            if (Date.now() - startedAt > timeoutMs) {
              setPhase('timeout');
              setMessage('等待新服务实例响应超时。请确认是否已处理 Windows UAC 弹窗，或检查命令行终端输出。');
              break;
            }

            try {
              const status = await api.getSystemStatus(signal);
              if (signal.aborted) return;
              if (status.instanceId && status.instanceId !== expectedOldId) {
                onReconnected(status);
                return;
              }
            } catch {
              // Expected while old worker exits and elevated worker starts
            }

            await abortableSleep(500, signal);
          }
        } finally {
          window.clearInterval(tickTimer);
        }
      };

      void pollLoop();

      return () => {
        window.clearInterval(tickTimer);
      };
    },
    [onReconnected]
  );

  useEffect(() => {
    const controller = new AbortController();
    let cleanupTick: (() => void) | undefined;

    const trigger = async () => {
      try {
        const res = await api.requestElevateRestart(controller.signal);
        if (controller.signal.aborted) return;
        const oldId = res.instanceId || previousInstanceId;
        cleanupTick = startPolling(oldId, controller);
      } catch (err) {
        if (controller.signal.aborted || isAbortError(err)) return;
        setPhase('error');
        setMessage(err instanceof Error ? err.message : '请求提权重启失败');
      }
    };

    if (pollRun === 0) {
      void trigger();
    } else {
      cleanupTick = startPolling(previousInstanceId, controller);
    }

    return () => {
      controller.abort();
      cleanupTick?.();
    };
  }, [pollRun, previousInstanceId, startPolling]);

  return (
    <div className="modal-backdrop">
      <div className="modal-card" style={{ width: 480 }}>
        <div className="modal-header">
          <span style={{ display: 'inline-flex', alignItems: 'center', gap: 8 }}>
            <ShieldPlus size={16} color="#fbbf24" />
            以管理员身份重启服务
          </span>
          {(phase === 'error' || phase === 'timeout') && (
            <button className="btn-icon" onClick={onClose}>
              <X size={16} />
            </button>
          )}
        </div>
        <div className="modal-body">
          <div style={{ display: 'flex', alignItems: 'flex-start', gap: 10 }}>
            {(phase === 'requesting' || phase === 'polling') && (
              <RefreshCw size={18} color="#60a5fa" className="spin" style={{ flexShrink: 0, marginTop: 2 }} />
            )}
            {(phase === 'error' || phase === 'timeout') && (
              <AlertTriangle size={18} color="#fbbf24" style={{ flexShrink: 0, marginTop: 2 }} />
            )}
            <div style={{ display: 'flex', flexDirection: 'column', gap: 6 }}>
              <div>{message}</div>
              {phase === 'polling' && (
                <div style={{ fontSize: 11.5, color: 'var(--text-secondary)' }}>
                  正在自动重连当前端口（已等待 <span className="mono">{elapsedSec}s</span>）... 若点击了「否」取消 UAC，服务将自动回退为标准权限并恢复连接。
                </div>
              )}
            </div>
          </div>
        </div>
        {(phase === 'error' || phase === 'timeout') && (
          <div className="modal-footer">
            <button className="btn" onClick={onClose}>
              关闭
            </button>
            <button className="btn btn-primary" onClick={() => setPollRun((n) => n + 1)}>
              <RefreshCw size={13} />
              重试连接
            </button>
          </div>
        )}
      </div>
    </div>
  );
}
