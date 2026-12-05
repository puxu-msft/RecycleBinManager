import { memo, useCallback, useEffect, useMemo, useRef, useState } from 'react';
import {
  AlertTriangle,
  CheckCircle2,
  ChevronDown,
  ChevronRight,
  ChevronsDownUp,
  ChevronsUpDown,
  Copy,
  Download,
  File,
  Folder,
  FolderOutput,
  FolderTree,
  HardDrive,
  Link2,
  RefreshCw,
  RotateCcw,
  ScrollText,
  Search,
  ShieldAlert,
  ShieldCheck,
  ShieldPlus,
  SkipForward,
  Trash2,
  X
} from 'lucide-react';
import { api, isAbortError } from '../api';
import type {
  AuditNodeKind,
  AuditOperationType,
  AuditQueryResponse,
  AuditRecordDetailResponse,
  AuditRecordStatus,
  AuditRecordSummary,
  AuditTreeNode
} from '../types';
import { copyToClipboard, formatBytes, formatDateTime, formatRelativeAge, healthLabel } from '../utils/format';

interface AuditLogModalProps {
  onClose: () => void;
  onNotify: (msg: string) => void;
}

interface SelectedTreeNodeInfo {
  nodeKey: string;
  fullPath: string;
  node: AuditTreeNode;
}

interface FlattenedTreeRow {
  nodeKey: string;
  fullPath: string;
  depth: number;
  hasChildren: boolean;
  isExpanded: boolean;
  node: AuditTreeNode;
}

const TREE_ROW_HEIGHT = 28;
const TREE_OVERSCAN = 12;

const OP_TYPE_META: Record<AuditOperationType, { label: string; className: string }> = {
  delete: { label: '永久删除', className: 'badge-op-delete' },
  restore: { label: '还原', className: 'badge-op-restore' },
  extract: { label: '提取', className: 'badge-op-extract' },
  elevate: { label: '提权重启', className: 'badge-op-elevate' }
};

const STATUS_META: Record<AuditRecordStatus, { label: string; className: string }> = {
  succeeded: { label: '成功', className: 'badge-normal' },
  partial: { label: '部分成功', className: 'badge-orphan_i' },
  failed: { label: '失败', className: 'badge-corrupted_i' },
  skipped: { label: '已跳过', className: 'badge-orphan_r' },
  accepted: { label: '已接受', className: 'badge-normal' },
  rejected: { label: '已拒绝', className: 'badge-corrupted_i' }
};

const CONFLICT_LABELS: Record<string, string> = {
  skip: '跳过冲突',
  rename: '自动重命名',
  overwrite: '覆盖已有'
};

const EXTRACT_MODE_LABELS: Record<string, string> = {
  preserve_structure: '保留目录结构',
  flat: '展平输出'
};

function joinPathSegment(parentPath: string, childName: string): string {
  if (!parentPath) return childName;
  if (!childName) return parentPath;
  if (parentPath.endsWith('\\')) return parentPath + childName;
  return `${parentPath}\\${childName}`;
}

function collectExpandableKeys(nodes: AuditTreeNode[], maxDepth: number): Set<string> {
  const out = new Set<string>();
  const stack: Array<{ node: AuditTreeNode; key: string; depth: number }> = [];
  for (let i = nodes.length - 1; i >= 0; i--) {
    stack.push({ node: nodes[i], key: `r-${i}`, depth: 0 });
  }

  while (stack.length > 0) {
    const { node, key, depth } = stack.pop()!;
    const children = node.children;
    if (children && children.length > 0) {
      if (depth < maxDepth) {
        out.add(key);
        for (let i = children.length - 1; i >= 0; i--) {
          stack.push({ node: children[i], key: `${key}-${i}`, depth: depth + 1 });
        }
      }
    }
  }
  return out;
}

function findFirstTargetOrNode(nodes: AuditTreeNode[]): SelectedTreeNodeInfo | null {
  let fallback: SelectedTreeNodeInfo | null = null;
  const stack: Array<{ node: AuditTreeNode; parentPath: string; key: string }> = [];
  for (let i = nodes.length - 1; i >= 0; i--) {
    stack.push({ node: nodes[i], parentPath: '', key: `r-${i}` });
  }

  while (stack.length > 0) {
    const { node, parentPath, key } = stack.pop()!;
    const fullPath = joinPathSegment(parentPath, node.name);
    if (node.isOperationTarget) {
      return { nodeKey: key, fullPath, node };
    }
    if (!fallback && node.nodeKind !== 'prefix') {
      fallback = { nodeKey: key, fullPath, node };
    }
    const children = node.children;
    if (children && children.length > 0) {
      for (let i = children.length - 1; i >= 0; i--) {
        stack.push({ node: children[i], parentPath: fullPath, key: `${key}-${i}` });
      }
    }
  }
  return fallback;
}

function flattenVisibleTree(roots: AuditTreeNode[], expandedKeys: Set<string>): FlattenedTreeRow[] {
  const rows: FlattenedTreeRow[] = [];
  const stack: Array<{ node: AuditTreeNode; parentPath: string; key: string; depth: number }> = [];
  for (let i = roots.length - 1; i >= 0; i--) {
    stack.push({ node: roots[i], parentPath: '', key: `r-${i}`, depth: 0 });
  }

  while (stack.length > 0) {
    const { node, parentPath, key, depth } = stack.pop()!;
    const fullPath = joinPathSegment(parentPath, node.name);
    const children = node.children;
    const hasChildren = Boolean(children && children.length > 0);
    const isExpanded = hasChildren && expandedKeys.has(key);

    rows.push({
      nodeKey: key,
      fullPath,
      depth,
      hasChildren,
      isExpanded,
      node
    });

    if (isExpanded && children) {
      for (let i = children.length - 1; i >= 0; i--) {
        stack.push({ node: children[i], parentPath: fullPath, key: `${key}-${i}`, depth: depth + 1 });
      }
    }
  }
  return rows;
}

function renderOpIcon(op: AuditOperationType) {
  switch (op) {
    case 'delete':
      return <Trash2 size={12} />;
    case 'restore':
      return <RotateCcw size={12} />;
    case 'extract':
      return <FolderOutput size={12} />;
    case 'elevate':
      return <ShieldPlus size={12} />;
  }
}

function renderNodeIcon(kind: AuditNodeKind) {
  switch (kind) {
    case 'prefix':
      return <FolderTree size={13} color="#60a5fa" />;
    case 'directory':
      return <Folder size={13} color="#fbbf24" />;
    case 'reparse_point':
      return <Link2 size={13} color="#c084fc" />;
    case 'file':
      return <File size={13} color="#9aa7b8" />;
    default:
      return <AlertTriangle size={13} color="#f87171" />;
  }
}

function nodeKindLabel(kind: AuditNodeKind): string {
  switch (kind) {
    case 'prefix':
      return '公共前缀';
    case 'directory':
      return '目录';
    case 'reparse_point':
      return '重解析点 / 符号链接';
    case 'file':
      return '文件';
    default:
      return '未知';
  }
}

const AuditTreeRow = memo(function AuditTreeRow({
  row,
  isSelected,
  onToggleExpand,
  onSelectRow
}: {
  row: FlattenedTreeRow;
  isSelected: boolean;
  onToggleExpand: (key: string) => void;
  onSelectRow: (row: FlattenedTreeRow) => void;
}) {
  const { node, nodeKey, fullPath, depth, hasChildren, isExpanded } = row;

  return (
    <div
      className={`audit-tree-row ${isSelected ? 'selected' : ''} ${node.nodeKind === 'prefix' ? 'is-prefix' : ''}`}
      style={{ paddingLeft: 8 + depth * 18 }}
      onClick={() => onSelectRow(row)}
    >
      <span
        className="audit-tree-caret"
        onClick={(e) => {
          if (!hasChildren) return;
          e.stopPropagation();
          onToggleExpand(nodeKey);
        }}
      >
        {hasChildren ? (isExpanded ? <ChevronDown size={13} /> : <ChevronRight size={13} />) : null}
      </span>
      <span className="audit-tree-icon">{renderNodeIcon(node.nodeKind)}</span>
      <span className="audit-tree-name mono" title={fullPath}>
        {node.name}
      </span>

      {node.nodeKind === 'prefix' && <span className="fs-tag">前缀</span>}
      {node.isOperationTarget && <span className="audit-target-pill">目标</span>}
      {node.isReparsePoint && <span className="badge badge-orphan_r">重解析点</span>}

      {node.resultStatus && (
        <span
          className={`badge ${
            node.resultStatus === 'succeeded'
              ? 'badge-normal'
              : node.resultStatus === 'skipped'
                ? 'badge-orphan_i'
                : 'badge-corrupted_i'
          }`}
        >
          {node.resultStatus === 'succeeded'
            ? '成功'
            : node.resultStatus === 'skipped'
              ? '跳过'
              : '失败'}
        </span>
      )}

      <span className="audit-tree-meta mono">
        {node.nodeKind === 'directory' &&
          node.descendantFileCount !== null &&
          node.descendantFileCount !== undefined && (
            <span style={{ marginRight: 8, color: 'var(--text-muted)' }}>
              {node.descendantFileCount} 文件
              {(node.descendantDirectoryCount ?? 0) > 0 ? ` / ${node.descendantDirectoryCount} 目录` : ''}
              {(node.descendantReparsePointCount ?? 0) > 0
                ? ` / ${node.descendantReparsePointCount} 链接`
                : ''}
            </span>
          )}
        {node.nodeKind !== 'reparse_point' ? formatBytes(node.sizeBytes) : '-'}
      </span>
    </div>
  );
});

const AuditListCard = memo(function AuditListCard({
  item,
  isActive,
  onSelect
}: {
  item: AuditRecordSummary;
  isActive: boolean;
  onSelect: (auditId: string) => void;
}) {
  const op = OP_TYPE_META[item.operationType] ?? { label: item.operationType, className: '' };
  const st = STATUS_META[item.status] ?? { label: item.status, className: '' };
  const formattedStartedAt = useMemo(() => formatDateTime(item.startedAtUtc), [item.startedAtUtc]);
  const relativeAge = useMemo(
    () => formatRelativeAge(item.startedAtUtc) || formattedStartedAt,
    [item.startedAtUtc, formattedStartedAt]
  );

  return (
    <div
      className={`audit-list-item ${isActive ? 'active' : ''}`}
      onClick={() => onSelect(item.auditId)}
    >
      <div className="audit-list-item-top">
        <div style={{ display: 'flex', alignItems: 'center', gap: 5 }}>
          <span className={`badge ${op.className}`}>
            {renderOpIcon(item.operationType)}
            {op.label}
          </span>
          <span className={`badge ${st.className}`}>{st.label}</span>
        </div>
        <span className="mono" style={{ fontSize: 11, color: 'var(--text-muted)' }} title={formattedStartedAt}>
          {relativeAge}
        </span>
      </div>

      <div className="audit-list-item-mid">
        <span style={{ display: 'inline-flex', alignItems: 'center', gap: 4 }}>
          {item.isAdministrator ? <ShieldCheck size={12} color="#4ade80" /> : <ShieldAlert size={12} color="#fbbf24" />}
          <span>{item.actorUser || '未知用户'}</span>
        </span>
        <span className="mono" style={{ color: 'var(--text-secondary)' }}>
          {item.operationType === 'elevate'
            ? item.requestParameters?.accepted
              ? '已接受提权'
              : '已拒绝'
            : `${item.succeededCount}/${item.requestedCount} 项 · ${item.totalNodeCount} 节点 · ${formatBytes(item.totalSizeBytes)}`}
        </span>
      </div>

      <div
        className="audit-list-item-path mono"
        title={item.samplePaths.join('\n') || item.requestParameters?.message || item.auditId}
      >
        {item.samplePaths[0] || item.requestParameters?.message || item.auditId}
        {item.samplePaths.length > 1 ? ` 等 ${item.requestedCount} 项` : ''}
      </div>
    </div>
  );
});

export function AuditLogModal({ onClose, onNotify }: AuditLogModalProps) {
  // List filters
  const [opFilter, setOpFilter] = useState<AuditOperationType | 'all'>('all');
  const [statusFilter, setStatusFilter] = useState<AuditRecordStatus | 'all'>('all');
  const [searchInput, setSearchInput] = useState('');
  const [fromLocal, setFromLocal] = useState('');
  const [toLocal, setToLocal] = useState('');
  const [page, setPage] = useState(1);
  const pageSize = 30;

  // List data
  const [listData, setListData] = useState<AuditQueryResponse | null>(null);
  const [listLoading, setListLoading] = useState(false);
  const [listError, setListError] = useState<string | null>(null);

  // Selected detail
  const [selectedAuditId, setSelectedAuditId] = useState<string | null>(null);
  const [treeSearch, setTreeSearch] = useState('');
  const [detailData, setDetailData] = useState<AuditRecordDetailResponse | null>(null);
  const [detailLoading, setDetailLoading] = useState(false);
  const [detailError, setDetailError] = useState<string | null>(null);
  const [expandedKeys, setExpandedKeys] = useState<Set<string>>(() => new Set());
  const [selectedNode, setSelectedNode] = useState<SelectedTreeNodeInfo | null>(null);
  const [exportingFmt, setExportingFmt] = useState<'json' | 'csv' | null>(null);

  // Virtual tree scroll state
  const treeScrollRef = useRef<HTMLDivElement | null>(null);
  const rafScrollRef = useRef<number | null>(null);
  const [treeScrollTop, setTreeScrollTop] = useState(0);
  const [treeViewportHeight, setTreeViewportHeight] = useState(360);

  const listAbortRef = useRef<AbortController | null>(null);
  const mountedRef = useRef(true);

  useEffect(() => {
    mountedRef.current = true;
    return () => {
      mountedRef.current = false;
      listAbortRef.current?.abort();
      if (rafScrollRef.current !== null) {
        window.cancelAnimationFrame(rafScrollRef.current);
      }
    };
  }, []);

  const loadList = useCallback(async () => {
    listAbortRef.current?.abort();
    const controller = new AbortController();
    listAbortRef.current = controller;

    setListLoading(true);
    setListError(null);
    try {
      const fromUtc = fromLocal ? new Date(fromLocal).toISOString() : null;
      const toUtc = toLocal ? new Date(toLocal).toISOString() : null;
      const res = await api.queryAuditLogs(
        {
          operationTypes: opFilter === 'all' ? undefined : [opFilter],
          statuses: statusFilter === 'all' ? undefined : [statusFilter],
          search: searchInput.trim() || undefined,
          fromUtc,
          toUtc,
          page,
          pageSize
        },
        controller.signal
      );
      if (controller.signal.aborted) return;
      setListData(res);
      setSelectedAuditId((prev) => {
        if (prev && res.items.some((i) => i.auditId === prev)) return prev;
        return res.items[0]?.auditId ?? null;
      });
    } catch (err) {
      if (isAbortError(err) || controller.signal.aborted) return;
      setListError(err instanceof Error ? err.message : '加载审计记录失败');
    } finally {
      if (listAbortRef.current === controller) {
        setListLoading(false);
      }
    }
  }, [opFilter, statusFilter, searchInput, fromLocal, toLocal, page]);

  useEffect(() => {
    const timer = window.setTimeout(() => {
      void loadList();
    }, 150);
    return () => {
      window.clearTimeout(timer);
      listAbortRef.current?.abort();
    };
  }, [loadList]);

  useEffect(() => {
    if (!selectedAuditId) {
      setDetailData(null);
      setSelectedNode(null);
      return;
    }

    const controller = new AbortController();
    const timer = window.setTimeout(() => {
      setDetailLoading(true);
      setDetailError(null);
      api
        .getAuditDetail(selectedAuditId, treeSearch, controller.signal)
        .then((res) => {
          if (controller.signal.aborted) return;
          setDetailData(res);
          const autoDepth = treeSearch.trim() ? 32 : 2;
          setExpandedKeys(collectExpandableKeys(res.roots, autoDepth));
          setSelectedNode(findFirstTargetOrNode(res.roots));
          setTreeScrollTop(0);
          if (treeScrollRef.current) {
            treeScrollRef.current.scrollTop = 0;
          }
        })
        .catch((err) => {
          if (!controller.signal.aborted && !isAbortError(err)) {
            setDetailError(err instanceof Error ? err.message : '加载审计详情失败');
          }
        })
        .finally(() => {
          if (!controller.signal.aborted) setDetailLoading(false);
        });
    }, treeSearch ? 180 : 0);

    return () => {
      controller.abort();
      window.clearTimeout(timer);
    };
  }, [selectedAuditId, treeSearch]);

  const summary = detailData?.summary ?? null;

  useEffect(() => {
    const el = treeScrollRef.current;
    if (!el) return;
    const measure = () => {
      if (el.clientHeight > 0) setTreeViewportHeight(el.clientHeight);
    };
    measure();
    if (typeof ResizeObserver === 'undefined') return;
    const ro = new ResizeObserver(measure);
    ro.observe(el);
    return () => ro.disconnect();
  }, [summary?.auditId]);

  const handleTreeScroll = useCallback(() => {
    if (rafScrollRef.current !== null) return;
    rafScrollRef.current = window.requestAnimationFrame(() => {
      rafScrollRef.current = null;
      const el = treeScrollRef.current;
      if (el) setTreeScrollTop(el.scrollTop);
    });
  }, []);

  const handleCopy = useCallback(
    async (label: string, val?: string | null) => {
      if (!val) return;
      const ok = await copyToClipboard(val);
      onNotify(ok ? `已复制${label}` : '复制失败');
    },
    [onNotify]
  );

  const handleExport = useCallback(
    async (format: 'json' | 'csv') => {
      if (!selectedAuditId) return;
      setExportingFmt(format);
      try {
        await api.exportAuditRecord(selectedAuditId, format);
        onNotify(
          format === 'json'
            ? '已导出树状审计记录 (JSON)'
            : '已导出逐文件展平审计明细 (CSV)'
        );
      } catch (err) {
        onNotify(err instanceof Error ? err.message : '导出失败');
      } finally {
        if (mountedRef.current) {
          setExportingFmt(null);
        }
      }
    },
    [selectedAuditId, onNotify]
  );

  const toggleExpand = useCallback((key: string) => {
    setExpandedKeys((prev) => {
      const next = new Set(prev);
      if (next.has(key)) next.delete(key);
      else next.add(key);
      return next;
    });
  }, []);

  const handleSelectTreeRow = useCallback(
    (row: FlattenedTreeRow) => {
      if (row.node.nodeKind === 'prefix' && row.hasChildren) {
        toggleExpand(row.nodeKey);
      }
      setSelectedNode({ nodeKey: row.nodeKey, fullPath: row.fullPath, node: row.node });
    },
    [toggleExpand]
  );

  const handleSelectAuditCard = useCallback((auditId: string) => {
    setSelectedAuditId(auditId);
    setTreeSearch('');
  }, []);

  const handleExpandAll = useCallback(() => {
    if (!detailData) return;
    setExpandedKeys(collectExpandableKeys(detailData.roots, 64));
  }, [detailData]);

  const handleCollapseAll = useCallback(() => {
    setExpandedKeys(new Set());
    setTreeScrollTop(0);
    if (treeScrollRef.current) {
      treeScrollRef.current.scrollTop = 0;
    }
  }, []);

  const handleResetFilters = useCallback(() => {
    setOpFilter('all');
    setStatusFilter('all');
    setSearchInput('');
    setFromLocal('');
    setToLocal('');
    setPage(1);
  }, []);

  const compressionRatioText = useMemo(() => {
    const s = detailData?.summary;
    if (!s || s.uncompressedBytes <= 0 || s.compressedBytes <= 0) return null;
    const savedPct = Math.max(0, (1 - s.compressedBytes / s.uncompressedBytes) * 100);
    return `${formatBytes(s.uncompressedBytes)} → ${formatBytes(s.compressedBytes)} (GZip 节省 ${savedPct.toFixed(1)}%)`;
  }, [detailData]);

  const visibleTreeRows = useMemo(
    () => (detailData && detailData.roots.length > 0 ? flattenVisibleTree(detailData.roots, expandedKeys) : []),
    [detailData, expandedKeys]
  );

  const totalTreeHeight = visibleTreeRows.length * TREE_ROW_HEIGHT;
  const startIndex = Math.max(0, Math.floor(treeScrollTop / TREE_ROW_HEIGHT) - TREE_OVERSCAN);
  const visibleCount = Math.ceil(treeViewportHeight / TREE_ROW_HEIGHT) + TREE_OVERSCAN * 2;
  const endIndex = Math.min(visibleTreeRows.length, startIndex + visibleCount);
  const visibleSlice = visibleTreeRows.slice(startIndex, endIndex);

  return (
    <div className="modal-backdrop" onClick={onClose}>
      <div className="modal-card audit-modal-card" onClick={(e) => e.stopPropagation()}>
        {/* Header */}
        <div className="modal-header">
          <div style={{ display: 'flex', alignItems: 'center', gap: 8, flexWrap: 'wrap' }}>
            <ScrollText size={16} color="#60a5fa" />
            <span>操作审计日志</span>
            <span className="metric-pill ok" title="严格执行 metadata_only_no_content_read：绝不读取或保存任何文件内容">
              仅元数据 · 零内容读取
            </span>
            {listData && (
              <span
                className="metric-pill"
                title={`本地存储目录：${listData.storageDirectory}\n内存环形缓冲区：${listData.recentRingBufferCount}/${listData.recentRingBufferCapacity}`}
              >
                <HardDrive size={12} />
                共 <strong>{listData.totalCount}</strong> 条
              </span>
            )}
          </div>
          <div style={{ display: 'flex', alignItems: 'center', gap: 6 }}>
            <button className="btn btn-sm" onClick={loadList} disabled={listLoading}>
              <RefreshCw size={12} className={listLoading ? 'spin' : ''} />
              刷新
            </button>
            <button className="btn-icon" onClick={onClose} title="关闭 (Esc)">
              <X size={16} />
            </button>
          </div>
        </div>

        {/* Filter Toolbar */}
        <div className="audit-toolbar">
          <div className="chip-group">
            {(
              [
                ['all', '全部操作'],
                ['delete', '永久删除'],
                ['restore', '还原'],
                ['extract', '提取'],
                ['elevate', '提权重启']
              ] as const
            ).map(([val, label]) => (
              <button
                key={val}
                className={`chip ${opFilter === val ? 'active' : ''}`}
                onClick={() => {
                  setOpFilter(val);
                  setPage(1);
                }}
              >
                {label}
              </button>
            ))}
          </div>

          <select
            className="select"
            value={statusFilter}
            onChange={(e) => {
              setStatusFilter(e.target.value as AuditRecordStatus | 'all');
              setPage(1);
            }}
          >
            <option value="all">全部状态</option>
            <option value="succeeded">成功</option>
            <option value="partial">部分成功</option>
            <option value="failed">失败</option>
            <option value="skipped">已跳过</option>
            <option value="accepted">已接受</option>
            <option value="rejected">已拒绝</option>
          </select>

          <div className="search-group" style={{ minWidth: 220, flex: 1 }}>
            <Search size={13} color="var(--text-muted)" />
            <input
              placeholder="搜索路径、文件名、用户、审计 ID、$I/$R 键或 FileId..."
              value={searchInput}
              onChange={(e) => {
                setSearchInput(e.target.value);
                setPage(1);
              }}
            />
            {searchInput && (
              <button className="btn-icon" onClick={() => setSearchInput('')} title="清空">
                <X size={12} />
              </button>
            )}
          </div>

          <input
            type="datetime-local"
            className="input"
            title="起始时间"
            value={fromLocal}
            onChange={(e) => {
              setFromLocal(e.target.value);
              setPage(1);
            }}
          />
          <span style={{ color: 'var(--text-muted)', fontSize: 11 }}>至</span>
          <input
            type="datetime-local"
            className="input"
            title="截止时间"
            value={toLocal}
            onChange={(e) => {
              setToLocal(e.target.value);
              setPage(1);
            }}
          />

          <button className="btn btn-sm" onClick={handleResetFilters}>
            重置
          </button>
        </div>

        {/* Two-Pane Body */}
        <div className="audit-split">
          {/* Left: History List */}
          <div className="audit-list-pane">
            {listError && (
              <div className="error-banner" style={{ margin: 8 }}>
                <AlertTriangle size={14} />
                <span>{listError}</span>
              </div>
            )}

            <div className="audit-list-scroll">
              {listLoading && !listData ? (
                <div className="empty-state">加载审计记录中...</div>
              ) : listData && listData.items.length > 0 ? (
                listData.items.map((item) => (
                  <AuditListCard
                    key={item.auditId}
                    item={item}
                    isActive={item.auditId === selectedAuditId}
                    onSelect={handleSelectAuditCard}
                  />
                ))
              ) : (
                <div className="empty-state">
                  <ScrollText size={26} />
                  <div>暂无匹配的审计记录</div>
                  <div style={{ fontSize: 11.5 }}>执行永久删除、还原、提取或提权重启后将自动留存记录</div>
                </div>
              )}
            </div>

            {listData && listData.totalCount > 0 && (
              <div className="pagination-bar" style={{ padding: '6px 10px' }}>
                <span className="mono" style={{ fontSize: 11.5 }}>
                  第 {listData.page} / {listData.totalPages} 页
                </span>
                <div style={{ display: 'flex', gap: 4 }}>
                  <button
                    className="btn btn-sm"
                    disabled={listData.page <= 1}
                    onClick={() => setPage((p) => Math.max(1, p - 1))}
                  >
                    上一页
                  </button>
                  <button
                    className="btn btn-sm"
                    disabled={listData.page >= listData.totalPages}
                    onClick={() => setPage((p) => Math.min(listData.totalPages, p + 1))}
                  >
                    下一页
                  </button>
                </div>
              </div>
            )}
          </div>

          {/* Right: Detail & Prefix-Compressed Tree */}
          <div className="audit-detail-pane">
            {!selectedAuditId ? (
              <div className="empty-state" style={{ flex: 1 }}>
                <FolderTree size={28} />
                <div>请在左侧选择一条审计记录查看树状文件元信息</div>
              </div>
            ) : detailLoading && !detailData ? (
              <div className="empty-state" style={{ flex: 1 }}>
                正在解压并加载树状审计详情...
              </div>
            ) : detailError ? (
              <div className="error-banner" style={{ margin: 12 }}>
                <AlertTriangle size={14} />
                <span>{detailError}</span>
              </div>
            ) : (
              summary && (
                <>
                  {/* Detail Header Summary */}
                  <div className="audit-detail-header">
                    <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: 8, flexWrap: 'wrap' }}>
                      <div style={{ display: 'flex', alignItems: 'center', gap: 6, flexWrap: 'wrap' }}>
                        <span className={`badge ${OP_TYPE_META[summary.operationType].className}`}>
                          {renderOpIcon(summary.operationType)}
                          {OP_TYPE_META[summary.operationType].label}
                        </span>
                        <span className={`badge ${STATUS_META[summary.status].className}`}>
                          {STATUS_META[summary.status].label}
                        </span>
                        <span className="mono" style={{ fontSize: 12, color: 'var(--text-secondary)' }}>
                          {summary.auditId}
                        </span>
                        <button
                          className="btn-icon"
                          onClick={() => handleCopy('审计 ID', summary.auditId)}
                          title="复制审计 ID"
                        >
                          <Copy size={12} />
                        </button>
                      </div>

                      <div style={{ display: 'flex', alignItems: 'center', gap: 6 }}>
                        <button
                          className="btn btn-sm"
                          disabled={exportingFmt !== null}
                          onClick={() => handleExport('json')}
                          title="保留前缀压缩树状结构导出 JSON"
                        >
                          <Download size={12} />
                          {exportingFmt === 'json' ? '导出中...' : '导出 JSON (树状)'}
                        </button>
                        <button
                          className="btn btn-sm btn-primary"
                          disabled={exportingFmt !== null}
                          onClick={() => handleExport('csv')}
                          title="展平全部目标与子文件并还原完整逻辑路径导出 CSV"
                        >
                          <Download size={12} />
                          {exportingFmt === 'csv' ? '导出中...' : '导出 CSV (逐文件)'}
                        </button>
                      </div>
                    </div>

                    {/* Meta stats row */}
                    <div className="audit-meta-grid">
                      <div>
                        <span className="audit-meta-label">执行时间：</span>
                        <span className="mono">{formatDateTime(summary.startedAtUtc)}</span>
                        <span style={{ color: 'var(--text-muted)', marginLeft: 6 }}>({summary.durationMs} ms)</span>
                      </div>
                      <div>
                        <span className="audit-meta-label">执行上下文：</span>
                        <span>
                          {summary.actorUser || '-'} ({summary.isAdministrator ? '管理员' : '标准权限'})
                          {summary.machineName ? ` · ${summary.machineName}` : ''}
                        </span>
                      </div>
                      {summary.operationType !== 'elevate' ? (
                        <div>
                          <span className="audit-meta-label">统计摘要：</span>
                          <span className="mono">
                            成功 {summary.succeededCount} / 跳过 {summary.skippedCount} / 失败 {summary.failedCount} ·{' '}
                            {summary.totalFileCount} 文件, {summary.totalDirectoryCount} 目录
                            {summary.totalReparsePointCount > 0 ? `, ${summary.totalReparsePointCount} 重解析点` : ''} ·{' '}
                            {formatBytes(summary.totalSizeBytes)}
                          </span>
                        </div>
                      ) : (
                        <div>
                          <span className="audit-meta-label">提权结果：</span>
                          <span>
                            HTTP {summary.requestParameters?.httpStatusCode ?? '-'} ·{' '}
                            {summary.requestParameters?.message || '-'}
                          </span>
                        </div>
                      )}
                      {compressionRatioText && (
                        <div>
                          <span className="audit-meta-label">前缀压缩存储：</span>
                          <span className="mono" style={{ color: '#93c5fd' }}>
                            {compressionRatioText}
                          </span>
                        </div>
                      )}
                    </div>

                    {/* Request parameters tags */}
                    {summary.requestParameters && (
                      <div style={{ display: 'flex', flexWrap: 'wrap', gap: 6, marginTop: 6 }}>
                        {summary.requestParameters.conflictStrategy && (
                          <span className="fs-tag">
                            冲突策略: {CONFLICT_LABELS[summary.requestParameters.conflictStrategy] ?? summary.requestParameters.conflictStrategy}
                          </span>
                        )}
                        {summary.requestParameters.extractMode && (
                          <span className="fs-tag">
                            提取模式: {EXTRACT_MODE_LABELS[summary.requestParameters.extractMode] ?? summary.requestParameters.extractMode}
                          </span>
                        )}
                        {summary.requestParameters.deleteAfterExtract !== null &&
                          summary.requestParameters.deleteAfterExtract !== undefined && (
                            <span className="fs-tag">
                              提取后删除: {summary.requestParameters.deleteAfterExtract ? '是' : '否'}
                            </span>
                          )}
                        {summary.requestParameters.targetDirectory && (
                          <span className="fs-tag" title={summary.requestParameters.targetDirectory}>
                            目标目录: {summary.requestParameters.targetDirectory}
                          </span>
                        )}
                        {summary.volumes.length > 0 && (
                          <span className="fs-tag">涉及卷: {summary.volumes.join(', ')}</span>
                        )}
                      </div>
                    )}
                  </div>

                  {/* Tree Search Bar */}
                  {summary.operationType !== 'elevate' && (
                    <div className="audit-tree-toolbar">
                      <div className="search-group" style={{ minWidth: 200, flex: 1 }}>
                        <Search size={12} color="var(--text-muted)" />
                        <input
                          placeholder="在当前审计树内检索路径、文件名、$I/$R 键或原生 FileId..."
                          value={treeSearch}
                          onChange={(e) => setTreeSearch(e.target.value)}
                        />
                        {treeSearch && (
                          <button className="btn-icon" onClick={() => setTreeSearch('')} title="清空">
                            <X size={12} />
                          </button>
                        )}
                      </div>
                      {detailData?.appliedSearch && (
                        <span className="metric-pill">
                          匹配 <strong>{detailData.matchedNodeCount ?? 0}</strong> 节点
                        </span>
                      )}
                      <button className="btn btn-sm" onClick={handleExpandAll} title="展开全部节点">
                        <ChevronsUpDown size={12} />
                        展开
                      </button>
                      <button className="btn btn-sm" onClick={handleCollapseAll} title="折叠全部节点">
                        <ChevronsDownUp size={12} />
                        折叠
                      </button>
                    </div>
                  )}

                  {/* Virtualized Tree Area */}
                  <div className="audit-tree-scroll" ref={treeScrollRef} onScroll={handleTreeScroll}>
                    {summary.operationType === 'elevate' ? (
                      <div className="empty-state" style={{ padding: 28 }}>
                        <ShieldPlus size={26} color="#fbbf24" />
                        <div>系统提权重启审计事件</div>
                        <div style={{ fontSize: 12, color: 'var(--text-secondary)', textAlign: 'center', maxWidth: 480 }}>
                          {summary.requestParameters?.message || '已记录提权重启请求上下文。'}
                        </div>
                      </div>
                    ) : visibleTreeRows.length > 0 ? (
                      <div style={{ height: totalTreeHeight, position: 'relative', minWidth: '100%' }}>
                        <div style={{ transform: `translateY(${startIndex * TREE_ROW_HEIGHT}px)`, willChange: 'transform' }}>
                          {visibleSlice.map((row) => (
                            <AuditTreeRow
                              key={row.nodeKey}
                              row={row}
                              isSelected={selectedNode?.nodeKey === row.nodeKey}
                              onToggleExpand={toggleExpand}
                              onSelectRow={handleSelectTreeRow}
                            />
                          ))}
                        </div>
                      </div>
                    ) : (
                      <div className="empty-state" style={{ padding: 28 }}>
                        {treeSearch ? '树内没有匹配当前关键字的节点' : '该审计记录没有文件树节点'}
                      </div>
                    )}
                  </div>

                  {/* Selected Node Inspector */}
                  {selectedNode && (
                    <div className="audit-inspector">
                      <div className="audit-inspector-header">
                        <div style={{ display: 'flex', alignItems: 'center', gap: 6, minWidth: 0 }}>
                          {renderNodeIcon(selectedNode.node.nodeKind)}
                          <span style={{ fontWeight: 600 }}>节点元信息</span>
                          <span className="fs-tag">{nodeKindLabel(selectedNode.node.nodeKind)}</span>
                          {selectedNode.node.isOperationTarget && (
                            <span className="audit-target-pill">操作目标</span>
                          )}
                          {selectedNode.node.resultStatus && (
                            <span style={{ display: 'inline-flex', alignItems: 'center', gap: 3, fontSize: 11.5 }}>
                              {selectedNode.node.resultStatus === 'succeeded' ? (
                                <CheckCircle2 size={12} color="#4ade80" />
                              ) : selectedNode.node.resultStatus === 'skipped' ? (
                                <SkipForward size={12} color="#fbbf24" />
                              ) : (
                                <AlertTriangle size={12} color="#f87171" />
                              )}
                              {selectedNode.node.resultMessage || selectedNode.node.resultStatus}
                            </span>
                          )}
                        </div>
                        <button
                          className="btn btn-sm"
                          onClick={() => handleCopy('完整逻辑路径', selectedNode.fullPath)}
                        >
                          <Copy size={11} />
                          复制路径
                        </button>
                      </div>

                      <div className="audit-inspector-grid">
                        <div className="audit-kv-full">
                          <span className="audit-meta-label">完整逻辑路径：</span>
                          <span className="mono kv-val">{selectedNode.fullPath}</span>
                        </div>

                        <div>
                          <span className="audit-meta-label">大小：</span>
                          <span className="mono">
                            {formatBytes(selectedNode.node.sizeBytes)} ({selectedNode.node.sizeBytes.toLocaleString()} B)
                            {selectedNode.node.recordedSizeBytes !== null &&
                              selectedNode.node.recordedSizeBytes !== undefined &&
                              selectedNode.node.recordedSizeBytes !== selectedNode.node.sizeBytes && (
                                <span style={{ color: 'var(--text-muted)' }}>
                                  {' '}
                                  ($I 记录: {formatBytes(selectedNode.node.recordedSizeBytes)})
                                </span>
                              )}
                          </span>
                        </div>

                        <div>
                          <span className="audit-meta-label">文件属性：</span>
                          <span className="mono">{selectedNode.node.attributes || '-'}</span>
                        </div>

                        <div>
                          <span className="audit-meta-label">创建时间：</span>
                          <span className="mono">{formatDateTime(selectedNode.node.createdAtUtc)}</span>
                        </div>

                        <div>
                          <span className="audit-meta-label">修改时间：</span>
                          <span className="mono">{formatDateTime(selectedNode.node.lastWriteAtUtc)}</span>
                        </div>

                        <div>
                          <span className="audit-meta-label">访问时间：</span>
                          <span className="mono">{formatDateTime(selectedNode.node.lastAccessAtUtc)}</span>
                        </div>

                        <div>
                          <span className="audit-meta-label">回收站删除时间：</span>
                          <span className="mono">{formatDateTime(selectedNode.node.deletedAtUtc)}</span>
                        </div>

                        <div className="audit-kv-full">
                          <span className="audit-meta-label">原生 FileId (O(1))：</span>
                          {selectedNode.node.nativeIdentity ? (
                            <span className="mono" style={{ display: 'inline-flex', alignItems: 'center', gap: 6, flexWrap: 'wrap' }}>
                              <span className="fs-tag">{selectedNode.node.nativeIdentity.kind}</span>
                              <span>Vol={selectedNode.node.nativeIdentity.volumeSerialNumber}</span>
                              <span>ID={selectedNode.node.nativeIdentity.fileId}</span>
                              {selectedNode.node.hardLinkCount ? (
                                <span style={{ color: 'var(--text-muted)' }}>
                                  (Links={selectedNode.node.hardLinkCount})
                                </span>
                              ) : null}
                              <button
                                className="btn-icon"
                                onClick={() =>
                                  handleCopy(
                                    '原生 FileId',
                                    `${selectedNode.node.nativeIdentity!.volumeSerialNumber}:${selectedNode.node.nativeIdentity!.fileId}`
                                  )
                                }
                                title="复制原生 FileId"
                              >
                                <Copy size={11} />
                              </button>
                            </span>
                          ) : (
                            <span style={{ color: 'var(--text-muted)' }}>无 / 未获取到</span>
                          )}
                        </div>

                        {selectedNode.node.isOperationTarget && (
                          <>
                            <div>
                              <span className="audit-meta-label">卷 / 文件系统：</span>
                              <span className="mono">
                                {selectedNode.node.volumeRoot || '-'} ({selectedNode.node.fileSystem || '-'})
                              </span>
                            </div>
                            <div>
                              <span className="audit-meta-label">用户 / SID：</span>
                              <span className="mono">
                                {selectedNode.node.accountName
                                  ? `${selectedNode.node.accountName} (${selectedNode.node.sid})`
                                  : selectedNode.node.sid || '-'}
                              </span>
                            </div>
                            <div>
                              <span className="audit-meta-label">$I/$R 键与状态：</span>
                              <span className="mono">
                                {selectedNode.node.recycleKey || '-'}
                                {selectedNode.node.iFileVersion ? ` · $I v${selectedNode.node.iFileVersion}` : ''}
                                {selectedNode.node.healthStatus ? ` · ${healthLabel(selectedNode.node.healthStatus)}` : ''}
                              </span>
                            </div>
                            {selectedNode.node.outputPath && (
                              <div className="audit-kv-full">
                                <span className="audit-meta-label">输出路径：</span>
                                <span className="mono kv-val">{selectedNode.node.outputPath}</span>
                              </div>
                            )}
                          </>
                        )}

                        {selectedNode.node.metadataError && (
                          <div className="audit-kv-full" style={{ color: '#fca5a5' }}>
                            <span className="audit-meta-label">采集提示：</span>
                            <span>{selectedNode.node.metadataError}</span>
                          </div>
                        )}
                      </div>
                    </div>
                  )}
                </>
              )
            )}
          </div>
        </div>
      </div>
    </div>
  );
}
