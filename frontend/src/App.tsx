import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { ShieldAlert, ShieldPlus, X } from 'lucide-react';
import { ApiError, api } from './api';
import { AuditLogModal } from './components/AuditLogModal';
import { BatchActionBar } from './components/BatchActionBar';
import {
  ElevationReconnectModal,
  ExtractModal,
  OrphanCleanupModal,
  PermanentDeleteModal,
  PresetModal,
  RestoreModal,
  ShortcutsModal
} from './components/BatchModals';
import { DetailDrawer } from './components/DetailDrawer';
import { FilterSortBar } from './components/FilterSortBar';
import { HeaderBar } from './components/HeaderBar';
import { ItemsTable } from './components/ItemsTable';
import { SidebarNav } from './components/SidebarNav';
import { StatsPanel } from './components/StatsPanel';
import type {
  ItemFilter,
  ItemQueryResponse,
  OverviewResponse,
  PresetDefinition,
  RecycleItem,
  SortCriterion,
  SystemStatus
} from './types';

const DEFAULT_SORT: SortCriterion[] = [{ field: 'deletedAt', direction: 'desc' }];

export function App() {
  const [overview, setOverview] = useState<OverviewResponse | null>(null);
  const [presets, setPresets] = useState<PresetDefinition[]>([]);
  const [filter, setFilter] = useState<ItemFilter>({});
  const [sort, setSort] = useState<SortCriterion[]>(DEFAULT_SORT);
  const [activePresetId, setActivePresetId] = useState<string | null>(null);
  const [page, setPage] = useState(1);
  const [pageSize, setPageSize] = useState(100);

  const [queryResult, setQueryResult] = useState<ItemQueryResponse | null>(null);
  const [loadingOverview, setLoadingOverview] = useState(false);
  const [loadingQuery, setLoadingQuery] = useState(false);
  const [refreshingVolume, setRefreshingVolume] = useState<string | null>(null);
  const [searchError, setSearchError] = useState<string | null>(null);

  const [showStats, setShowStats] = useState(true);
  const [dismissRestrictionBanner, setDismissRestrictionBanner] = useState(false);
  const [selectedIds, setSelectedIds] = useState<Set<string>>(new Set());
  const [selectedAllBytes, setSelectedAllBytes] = useState<number | null>(null);
  const [lastSelectedIdx, setLastSelectedIdx] = useState<number | null>(null);
  const [inspectedItem, setInspectedItem] = useState<RecycleItem | null>(null);

  // Modals
  const [modalMode, setModalMode] = useState<
    | null
    | { type: 'restore'; ids: string[] }
    | { type: 'extract'; ids: string[] }
    | { type: 'delete'; ids: string[] }
    | { type: 'orphan_cleanup' }
    | { type: 'preset'; editing: PresetDefinition | null }
    | { type: 'audit' }
    | { type: 'shortcuts' }
    | { type: 'elevating'; previousInstanceId: string }
  >(null);

  const [toast, setToast] = useState<string | null>(null);
  const toastTimer = useRef<number | null>(null);
  const searchInputRef = useRef<HTMLInputElement | null>(null);

  const notify = useCallback((msg: string) => {
    setToast(msg);
    if (toastTimer.current) window.clearTimeout(toastTimer.current);
    toastTimer.current = window.setTimeout(() => setToast(null), 3200);
  }, []);

  const loadOverview = useCallback(async () => {
    setLoadingOverview(true);
    try {
      const [ov, pr] = await Promise.all([api.getOverview(), api.getPresets()]);
      setOverview(ov);
      setPresets(pr);
    } catch (err) {
      notify(err instanceof Error ? err.message : '加载总览失败');
    } finally {
      setLoadingOverview(false);
    }
  }, [notify]);

  const runQuery = useCallback(
    async (f: ItemFilter, s: SortCriterion[], p: number, ps: number) => {
      setLoadingQuery(true);
      try {
        const res = await api.queryItems({ filter: f, sort: s, page: p, pageSize: ps });
        setQueryResult(res);
        setSearchError(null);
      } catch (err) {
        if (err instanceof ApiError && err.field === 'search') {
          setSearchError(err.message);
        } else {
          notify(err instanceof Error ? err.message : '查询失败');
        }
      } finally {
        setLoadingQuery(false);
      }
    },
    [notify]
  );

  useEffect(() => {
    loadOverview();
  }, [loadOverview]);

  useEffect(() => {
    const timer = window.setTimeout(() => {
      runQuery(filter, sort, page, pageSize);
    }, 120);
    return () => window.clearTimeout(timer);
  }, [filter, sort, page, pageSize, runQuery]);

  const handleRefreshAll = useCallback(async () => {
    setLoadingOverview(true);
    try {
      const ov = await api.refreshScan();
      setOverview(ov);
      await runQuery(filter, sort, page, pageSize);
      notify(`全量刷新完成（${ov.stats.totalItems} 项，耗时 ${ov.scanDurationMs} ms）`);
    } catch (err) {
      notify(err instanceof Error ? err.message : '刷新失败');
    } finally {
      setLoadingOverview(false);
    }
  }, [filter, sort, page, pageSize, runQuery, notify]);

  const handleRefreshVolume = useCallback(
    async (volumeRoot: string) => {
      setRefreshingVolume(volumeRoot);
      try {
        const ov = await api.refreshScan(volumeRoot);
        setOverview(ov);
        await runQuery(filter, sort, page, pageSize);
        notify(`卷 ${volumeRoot} 刷新完成`);
      } catch (err) {
        notify(err instanceof Error ? err.message : '刷新卷失败');
      } finally {
        setRefreshingVolume(null);
      }
    },
    [filter, sort, page, pageSize, runQuery, notify]
  );

  const handleAfterMutation = useCallback(async () => {
    setSelectedIds(new Set());
    setSelectedAllBytes(null);
    setInspectedItem(null);
    try {
      const ov = await api.getOverview();
      setOverview(ov);
      await runQuery(filter, sort, page, pageSize);
    } catch {
      // ignore
    }
  }, [filter, sort, page, pageSize, runQuery]);

  const updateFilter = useCallback((next: ItemFilter) => {
    setActivePresetId(null);
    setFilter(next);
    setPage(1);
    setSelectedAllBytes(null);
  }, []);

  const updateSort = useCallback((next: SortCriterion[]) => {
    setActivePresetId(null);
    setSort(next);
    setPage(1);
  }, []);

  const items = queryResult?.items ?? [];

  const handleToggleRowSelect = useCallback(
    (itemId: string, idx: number, shiftKey: boolean) => {
      setSelectedAllBytes(null);
      setSelectedIds((prev) => {
        const next = new Set(prev);
        if (shiftKey && lastSelectedIdx !== null && items.length > 0) {
          const [start, end] = [Math.min(lastSelectedIdx, idx), Math.max(lastSelectedIdx, idx)];
          for (let i = start; i <= end; i++) {
            if (items[i]) next.add(items[i].id);
          }
        } else {
          if (next.has(itemId)) next.delete(itemId);
          else next.add(itemId);
        }
        return next;
      });
      setLastSelectedIdx(idx);
    },
    [items, lastSelectedIdx]
  );

  const handleToggleSelectAllPage = useCallback(() => {
    setSelectedAllBytes(null);
    const allSelected = items.length > 0 && items.every((i) => selectedIds.has(i.id));
    setSelectedIds((prev) => {
      const next = new Set(prev);
      if (allSelected) {
        items.forEach((i) => next.delete(i.id));
      } else {
        items.forEach((i) => next.add(i.id));
      }
      return next;
    });
  }, [items, selectedIds]);

  const handleSelectAllMatching = useCallback(async () => {
    try {
      const res = await api.selectAllIds(filter, sort);
      setSelectedIds(new Set(res.ids));
      setSelectedAllBytes(res.totalSizeBytes);
      notify(`已全选当前筛选的全部 ${res.totalCount.toLocaleString()} 项`);
    } catch (err) {
      notify(err instanceof Error ? err.message : '全选失败');
    }
  }, [filter, sort, notify]);

  const selectedBytesEstimate = useMemo(() => {
    if (selectedAllBytes !== null) return selectedAllBytes;
    if (selectedIds.size === 0) return 0;
    let sum = 0;
    let matchedInPage = 0;
    for (const it of items) {
      if (selectedIds.has(it.id)) {
        sum += it.sizeBytes;
        matchedInPage++;
      }
    }
    return matchedInPage === selectedIds.size ? sum : null;
  }, [items, selectedIds, selectedAllBytes]);

  // Global keyboard shortcuts
  useEffect(() => {
    const onKeyDown = (e: KeyboardEvent) => {
      const target = e.target as HTMLElement | null;
      const isInput =
        target && (target.tagName === 'INPUT' || target.tagName === 'TEXTAREA' || target.tagName === 'SELECT');

      if (e.key === 'F5') {
        e.preventDefault();
        handleRefreshAll();
        return;
      }

      if (e.key === 'Escape') {
        if (modalMode) setModalMode(null);
        else if (inspectedItem) setInspectedItem(null);
        else if (selectedIds.size > 0) {
          setSelectedIds(new Set());
          setSelectedAllBytes(null);
        }
        return;
      }

      if (isInput || modalMode) return;

      if (e.key === '/') {
        e.preventDefault();
        searchInputRef.current?.focus();
      } else if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'a') {
        e.preventDefault();
        handleToggleSelectAllPage();
      } else if (e.key === 'Delete' && selectedIds.size > 0) {
        e.preventDefault();
        setModalMode({ type: 'delete', ids: Array.from(selectedIds) });
      }
    };

    window.addEventListener('keydown', onKeyDown);
    return () => window.removeEventListener('keydown', onKeyDown);
  }, [modalMode, inspectedItem, selectedIds, handleRefreshAll, handleToggleSelectAllPage]);

  const availableFileSystems = useMemo(() => {
    if (!overview) return [];
    const set = new Set<string>();
    overview.volumes.forEach((v) => {
      if (v.fileSystem) set.add(v.fileSystem);
    });
    return Array.from(set).sort();
  }, [overview]);

  const anomalyCount = overview
    ? overview.stats.orphanICount + overview.stats.orphanRCount + overview.stats.corruptedICount
    : 0;

  const toggleVolume = (volumeRoot: string) => {
    const cur = new Set(filter.volumes ?? []);
    if (cur.has(volumeRoot)) cur.delete(volumeRoot);
    else cur.add(volumeRoot);
    updateFilter({ ...filter, volumes: cur.size > 0 ? Array.from(cur) : undefined });
  };

  const toggleSid = (sid: string) => {
    const cur = new Set(filter.sids ?? []);
    if (cur.has(sid)) cur.delete(sid);
    else cur.add(sid);
    updateFilter({ ...filter, sids: cur.size > 0 ? Array.from(cur) : undefined });
  };

  const applyAgeFilter = (ageKey: string) => {
    const now = new Date();
    const daysAgoIso = (d: number) => new Date(now.getTime() - d * 86400_000).toISOString();
    const base: ItemFilter = {
      ...filter,
      deletedWithinDays: null,
      deletedOlderThanDays: null,
      deletedAfterUtc: null,
      deletedBeforeUtc: null
    };
    if (ageKey === '1d') base.deletedWithinDays = 1;
    else if (ageKey === '7d') {
      base.deletedAfterUtc = daysAgoIso(7);
      base.deletedBeforeUtc = daysAgoIso(1);
    } else if (ageKey === '30d') {
      base.deletedAfterUtc = daysAgoIso(30);
      base.deletedBeforeUtc = daysAgoIso(7);
    } else if (ageKey === '90d') {
      base.deletedAfterUtc = daysAgoIso(90);
      base.deletedBeforeUtc = daysAgoIso(30);
    } else if (ageKey === '90d+') {
      base.deletedOlderThanDays = 90;
    }
    updateFilter(base);
  };

  const handleQuickColumnSort = (field: string, shiftKey: boolean) => {
    const existingIdx = sort.findIndex((s) => s.field.toLowerCase() === field.toLowerCase());
    if (shiftKey) {
      if (existingIdx >= 0) {
        const next = sort.map((s, i) =>
          i === existingIdx ? { ...s, direction: s.direction === 'asc' ? ('desc' as const) : ('asc' as const) } : s
        );
        updateSort(next);
      } else {
        updateSort([...sort, { field, direction: 'desc' }]);
      }
    } else {
      if (existingIdx === 0 && sort.length === 1) {
        updateSort([{ field, direction: sort[0].direction === 'asc' ? 'desc' : 'asc' }]);
      } else {
        updateSort([{ field, direction: field === 'originalName' || field === 'originalPath' ? 'asc' : 'desc' }]);
      }
    }
  };

  const handleApplyPreset = (preset: PresetDefinition) => {
    setFilter(preset.filter ?? {});
    setSort(preset.sort?.length ? preset.sort : DEFAULT_SORT);
    setActivePresetId(preset.id);
    setPage(1);
    notify(`已应用方案：${preset.name}`);
  };

  const handleDeletePreset = async (preset: PresetDefinition) => {
    try {
      await api.deletePreset(preset.id);
      setPresets((prev) => prev.filter((p) => p.id !== preset.id));
      if (activePresetId === preset.id) setActivePresetId(null);
      notify(`已删除自定义方案：${preset.name}`);
    } catch (err) {
      notify(err instanceof Error ? err.message : '删除方案失败');
    }
  };

  const handleItemMeasured = (itemId: string, actualBytes: number, childCount: number) => {
    setQueryResult((prev) =>
      prev
        ? {
            ...prev,
            items: prev.items.map((it) =>
              it.id === itemId ? { ...it, actualDiskSizeBytes: actualBytes, childItemCount: childCount } : it
            )
          }
        : prev
    );
    setInspectedItem((prev) =>
      prev && prev.id === itemId ? { ...prev, actualDiskSizeBytes: actualBytes, childItemCount: childCount } : prev
    );
  };

  const handleExport = async (format: 'csv' | 'json') => {
    try {
      await api.exportItems(format, filter, sort);
      notify(`已导出当前筛选结果为 ${format.toUpperCase()}`);
    } catch (err) {
      notify(err instanceof Error ? err.message : '导出失败');
    }
  };

  const handleRequestElevate = useCallback(() => {
    if (!overview) return;
    if (overview.isAdministrator) {
      notify('当前已经以管理员权限运行');
      return;
    }
    if (!overview.canElevateRestart) {
      notify('当前进程未使用默认命令行 Wrapper 启动，无法自动提权重启');
      return;
    }
    setModalMode({ type: 'elevating', previousInstanceId: overview.instanceId });
  }, [overview, notify]);

  const handleElevationReconnected = useCallback(
    async (status: SystemStatus) => {
      setModalMode(null);
      setDismissRestrictionBanner(false);
      if (status.isAdministrator) {
        setLoadingOverview(true);
        try {
          const ov = await api.refreshScan();
          setOverview(ov);
          await runQuery(filter, sort, page, pageSize);
          notify(`已切换为管理员权限并完成全量重扫（${ov.stats.totalItems} 项）`);
        } catch (err) {
          notify(err instanceof Error ? err.message : '提权后刷新失败');
        } finally {
          setLoadingOverview(false);
        }
      } else if (status.lastElevationOutcome === 'cancelled') {
        await loadOverview();
        notify('已取消 Windows UAC 提权，服务已继续以标准权限运行');
      } else if (status.lastElevationOutcome === 'failed') {
        await loadOverview();
        notify(status.lastElevationMessage || '提权重启失败，已回退到标准权限运行');
      } else {
        await loadOverview();
        notify('已重新连接到服务');
      }
    },
    [filter, sort, page, pageSize, runQuery, loadOverview, notify]
  );

  const canElevateRestart = Boolean(overview?.canElevateRestart);

  return (
    <div className="app-shell">
      <HeaderBar
        overview={overview}
        loading={loadingOverview}
        showStats={showStats}
        onToggleStats={() => setShowStats((v) => !v)}
        onRefreshAll={handleRefreshAll}
        onOpenAuditLog={() => setModalMode({ type: 'audit' })}
        onOpenShortcuts={() => setModalMode({ type: 'shortcuts' })}
        onRequestElevate={handleRequestElevate}
      />

      {overview && !overview.isAdministrator && overview.hasAccessRestrictions && !dismissRestrictionBanner && (
        <div className="elevation-banner">
          <div style={{ display: 'flex', alignItems: 'center', gap: 8, minWidth: 0 }}>
            <ShieldAlert size={16} color="#fbbf24" style={{ flexShrink: 0 }} />
            <span
              style={{ overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' }}
              title={overview.restrictedDetails.join('\n')}
            >
              当前以标准权限运行，扫描发现{' '}
              {overview.restrictedVolumeCount > 0 && <strong>{overview.restrictedVolumeCount} 个卷</strong>}
              {overview.restrictedVolumeCount > 0 && overview.restrictedUserBinCount > 0 && '、'}
              {overview.restrictedUserBinCount > 0 && (
                <strong>{overview.restrictedUserBinCount} 个其他用户 SID 目录</strong>
              )}
              {' '}权限受限未能读取（悬停查看明细）。
            </span>
          </div>
          <div style={{ display: 'flex', alignItems: 'center', gap: 6, flexShrink: 0 }}>
            <button
              className="btn btn-sm btn-amber"
              disabled={!overview.canElevateRestart}
              onClick={handleRequestElevate}
              title={
                overview.canElevateRestart
                  ? '触发 Windows UAC 以管理员身份重启服务并自动重扫'
                  : '需通过默认命令行入口（非 --worker）启动才支持自动提权重启'
              }
            >
              <ShieldPlus size={13} />
              以管理员身份重启
            </button>
            <button
              className="btn-icon"
              onClick={() => setDismissRestrictionBanner(true)}
              title="暂时隐藏此提醒"
            >
              <X size={14} />
            </button>
          </div>
        </div>
      )}

      <div className="workspace-body">
        <SidebarNav
          volumes={overview?.volumes ?? []}
          userBins={overview?.userBins ?? []}
          presets={presets}
          filter={filter}
          activePresetId={activePresetId}
          refreshingVolume={refreshingVolume}
          onToggleVolume={toggleVolume}
          onRefreshVolume={handleRefreshVolume}
          onToggleSid={toggleSid}
          onApplyPreset={handleApplyPreset}
          onCreatePreset={() => setModalMode({ type: 'preset', editing: null })}
          onEditPreset={(p) => setModalMode({ type: 'preset', editing: p })}
          onDeletePreset={handleDeletePreset}
        />

        <main className="main-pane">
          {showStats && overview && (
            <StatsPanel
              stats={overview.stats}
              onSelectVolume={(vol) => updateFilter({ ...filter, volumes: [vol] })}
              onSelectSid={(sid) => updateFilter({ ...filter, sids: [sid] })}
              onSelectExtension={(ext) => updateFilter({ ...filter, includeExtensions: [ext] })}
              onSelectAge={applyAgeFilter}
            />
          )}

          <FilterSortBar
            filter={filter}
            sort={sort}
            searchError={searchError}
            availableFileSystems={availableFileSystems}
            searchInputRef={searchInputRef}
            onChangeFilter={updateFilter}
            onChangeSort={updateSort}
            onResetAll={() => {
              setFilter({});
              setSort(DEFAULT_SORT);
              setActivePresetId(null);
              setPage(1);
              setSearchError(null);
            }}
            onSavePreset={() => setModalMode({ type: 'preset', editing: null })}
            onQuickAnomalies={() =>
              updateFilter({
                ...filter,
                healthStatuses: ['orphan_i', 'orphan_r', 'corrupted_i']
              })
            }
          />

          <BatchActionBar
            selectedCount={selectedIds.size}
            selectedBytesEstimate={selectedBytesEstimate}
            pageItemCount={items.length}
            totalMatchingCount={queryResult?.totalCount ?? 0}
            totalMatchingBytes={queryResult?.totalSizeBytes ?? 0}
            anomalyCount={anomalyCount}
            onSelectPage={handleToggleSelectAllPage}
            onSelectAllMatching={handleSelectAllMatching}
            onClearSelection={() => {
              setSelectedIds(new Set());
              setSelectedAllBytes(null);
            }}
            onRestoreSelected={() => setModalMode({ type: 'restore', ids: Array.from(selectedIds) })}
            onExtractSelected={() => setModalMode({ type: 'extract', ids: Array.from(selectedIds) })}
            onDeleteSelected={() => setModalMode({ type: 'delete', ids: Array.from(selectedIds) })}
            onOpenOrphanCleanup={() => setModalMode({ type: 'orphan_cleanup' })}
            onExport={handleExport}
          />

          <ItemsTable
            items={items}
            loading={loadingQuery}
            selectedIds={selectedIds}
            inspectedId={inspectedItem?.id ?? null}
            sort={sort}
            page={queryResult?.page ?? page}
            pageSize={pageSize}
            totalCount={queryResult?.totalCount ?? 0}
            totalPages={queryResult?.totalPages ?? 1}
            onToggleRowSelect={handleToggleRowSelect}
            onToggleSelectAllPage={handleToggleSelectAllPage}
            onInspectItem={setInspectedItem}
            onQuickColumnSort={handleQuickColumnSort}
            onChangePage={setPage}
            onChangePageSize={(sz) => {
              setPageSize(sz);
              setPage(1);
            }}
          />
        </main>

        {inspectedItem && (
          <DetailDrawer
            item={inspectedItem}
            canElevateRestart={canElevateRestart}
            onClose={() => setInspectedItem(null)}
            onNotify={notify}
            onItemMeasured={handleItemMeasured}
            onActionRestore={(it) => setModalMode({ type: 'restore', ids: [it.id] })}
            onActionExtract={(it) => setModalMode({ type: 'extract', ids: [it.id] })}
            onActionDelete={(it) => setModalMode({ type: 'delete', ids: [it.id] })}
            onRequestElevate={handleRequestElevate}
          />
        )}
      </div>

      {/* Modals */}
      {modalMode?.type === 'restore' && (
        <RestoreModal
          itemIds={modalMode.ids}
          canElevateRestart={canElevateRestart}
          onRequestElevate={handleRequestElevate}
          onClose={() => setModalMode(null)}
          onCompleted={handleAfterMutation}
        />
      )}

      {modalMode?.type === 'extract' && (
        <ExtractModal
          itemIds={modalMode.ids}
          canElevateRestart={canElevateRestart}
          onRequestElevate={handleRequestElevate}
          onClose={() => setModalMode(null)}
          onCompleted={handleAfterMutation}
        />
      )}

      {modalMode?.type === 'delete' && (
        <PermanentDeleteModal
          itemIds={modalMode.ids}
          canElevateRestart={canElevateRestart}
          onRequestElevate={handleRequestElevate}
          onClose={() => setModalMode(null)}
          onCompleted={handleAfterMutation}
        />
      )}

      {modalMode?.type === 'orphan_cleanup' && overview && (
        <OrphanCleanupModal
          stats={overview.stats}
          canElevateRestart={canElevateRestart}
          onRequestElevate={handleRequestElevate}
          onClose={() => setModalMode(null)}
          onCompleted={handleAfterMutation}
          onExtractOrphanR={(ids) => setModalMode({ type: 'extract', ids })}
        />
      )}

      {modalMode?.type === 'elevating' && (
        <ElevationReconnectModal
          previousInstanceId={modalMode.previousInstanceId}
          onReconnected={handleElevationReconnected}
          onClose={() => setModalMode(null)}
        />
      )}

      {modalMode?.type === 'preset' && (
        <PresetModal
          editingPreset={modalMode.editing}
          currentFilter={filter}
          currentSort={sort}
          onClose={() => setModalMode(null)}
          onSaved={async (saved) => {
            const pr = await api.getPresets();
            setPresets(pr);
            setActivePresetId(saved.id);
            setModalMode(null);
            notify(`方案「${saved.name}」已保存`);
          }}
        />
      )}

      {modalMode?.type === 'audit' && (
        <AuditLogModal onClose={() => setModalMode(null)} onNotify={notify} />
      )}

      {modalMode?.type === 'shortcuts' && <ShortcutsModal onClose={() => setModalMode(null)} />}

      {toast && <div className="toast">{toast}</div>}
    </div>
  );
}
