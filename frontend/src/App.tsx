import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { ShieldAlert, ShieldPlus, X } from 'lucide-react';
import { ApiError, api, isAbortError } from './api';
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
  SystemStatus,
  UserBinInfo,
  VolumeInfo
} from './types';

const DEFAULT_SORT: SortCriterion[] = [{ field: 'deletedAt', direction: 'desc' }];
const EMPTY_VOLUMES: VolumeInfo[] = [];
const EMPTY_USER_BINS: UserBinInfo[] = [];
const EMPTY_ITEMS: RecycleItem[] = [];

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
  const [selectedIds, setSelectedIds] = useState<Set<string>>(() => new Set());
  const [selectedAllBytes, setSelectedAllBytes] = useState<number | null>(null);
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
  const queryAbortRef = useRef<AbortController | null>(null);
  const lastSelectedIdxRef = useRef<number | null>(null);

  const items = queryResult?.items ?? EMPTY_ITEMS;

  // Refs holding latest state so memoized child callbacks and the global keydown listener remain stable.
  const latestRef = useRef({
    filter,
    sort,
    page,
    pageSize,
    items,
    selectedIds,
    modalMode,
    inspectedItem,
    overview
  });
  latestRef.current = {
    filter,
    sort,
    page,
    pageSize,
    items,
    selectedIds,
    modalMode,
    inspectedItem,
    overview
  };

  useEffect(() => {
    return () => {
      if (toastTimer.current !== null) {
        window.clearTimeout(toastTimer.current);
      }
      queryAbortRef.current?.abort();
    };
  }, []);

  const notify = useCallback((msg: string) => {
    setToast(msg);
    if (toastTimer.current !== null) window.clearTimeout(toastTimer.current);
    toastTimer.current = window.setTimeout(() => {
      toastTimer.current = null;
      setToast(null);
    }, 3200);
  }, []);

  const loadOverview = useCallback(
    async (signal?: AbortSignal) => {
      setLoadingOverview(true);
      try {
        const [ov, pr] = await Promise.all([api.getOverview(signal), api.getPresets(signal)]);
        if (signal?.aborted) return;
        setOverview(ov);
        setPresets(pr);
      } catch (err) {
        if (!isAbortError(err)) {
          notify(err instanceof Error ? err.message : '加载总览失败');
        }
      } finally {
        if (!signal?.aborted) {
          setLoadingOverview(false);
        }
      }
    },
    [notify]
  );

  const runQuery = useCallback(
    async (f: ItemFilter, s: SortCriterion[], p: number, ps: number) => {
      queryAbortRef.current?.abort();
      const controller = new AbortController();
      queryAbortRef.current = controller;

      setLoadingQuery(true);
      try {
        const res = await api.queryItems({ filter: f, sort: s, page: p, pageSize: ps }, controller.signal);
        if (controller.signal.aborted) return;
        setQueryResult(res);
        setSearchError(null);
      } catch (err) {
        if (isAbortError(err)) return;
        if (err instanceof ApiError && err.field === 'search') {
          setSearchError(err.message);
        } else {
          notify(err instanceof Error ? err.message : '查询失败');
        }
      } finally {
        if (queryAbortRef.current === controller) {
          setLoadingQuery(false);
        }
      }
    },
    [notify]
  );

  useEffect(() => {
    const controller = new AbortController();
    void loadOverview(controller.signal);
    return () => controller.abort();
  }, [loadOverview]);

  useEffect(() => {
    const timer = window.setTimeout(() => {
      void runQuery(filter, sort, page, pageSize);
    }, 120);
    return () => {
      window.clearTimeout(timer);
      queryAbortRef.current?.abort();
    };
  }, [filter, sort, page, pageSize, runQuery]);

  const handleRefreshAll = useCallback(async () => {
    setLoadingOverview(true);
    try {
      const ov = await api.refreshScan();
      setOverview(ov);
      const { filter: f, sort: s, page: p, pageSize: ps } = latestRef.current;
      await runQuery(f, s, p, ps);
      notify(`全量刷新完成（${ov.stats.totalItems} 项，耗时 ${ov.scanDurationMs} ms）`);
    } catch (err) {
      if (!isAbortError(err)) {
        notify(err instanceof Error ? err.message : '刷新失败');
      }
    } finally {
      setLoadingOverview(false);
    }
  }, [runQuery, notify]);

  const handleRefreshVolume = useCallback(
    async (volumeRoot: string) => {
      setRefreshingVolume(volumeRoot);
      try {
        const ov = await api.refreshScan(volumeRoot);
        setOverview(ov);
        const { filter: f, sort: s, page: p, pageSize: ps } = latestRef.current;
        await runQuery(f, s, p, ps);
        notify(`卷 ${volumeRoot} 刷新完成`);
      } catch (err) {
        if (!isAbortError(err)) {
          notify(err instanceof Error ? err.message : '刷新卷失败');
        }
      } finally {
        setRefreshingVolume(null);
      }
    },
    [runQuery, notify]
  );

  const handleAfterMutation = useCallback(async () => {
    setSelectedIds(new Set());
    setSelectedAllBytes(null);
    lastSelectedIdxRef.current = null;
    setInspectedItem(null);
    try {
      const ov = await api.getOverview();
      setOverview(ov);
      const { filter: f, sort: s, page: p, pageSize: ps } = latestRef.current;
      await runQuery(f, s, p, ps);
    } catch {
      // ignore
    }
  }, [runQuery]);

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

  const handleToggleRowSelect = useCallback((itemId: string, idx: number, shiftKey: boolean) => {
    setSelectedAllBytes(null);
    const currentItems = latestRef.current.items;
    const prevIdx = lastSelectedIdxRef.current;
    setSelectedIds((prev) => {
      const next = new Set(prev);
      if (shiftKey && prevIdx !== null && currentItems.length > 0) {
        const [start, end] = [Math.min(prevIdx, idx), Math.max(prevIdx, idx)];
        for (let i = start; i <= end; i++) {
          if (currentItems[i]) next.add(currentItems[i].id);
        }
      } else {
        if (next.has(itemId)) next.delete(itemId);
        else next.add(itemId);
      }
      return next;
    });
    lastSelectedIdxRef.current = idx;
  }, []);

  const handleToggleSelectAllPage = useCallback(() => {
    setSelectedAllBytes(null);
    const currentItems = latestRef.current.items;
    setSelectedIds((prev) => {
      const allSelected = currentItems.length > 0 && currentItems.every((i) => prev.has(i.id));
      const next = new Set(prev);
      if (allSelected) {
        currentItems.forEach((i) => next.delete(i.id));
      } else {
        currentItems.forEach((i) => next.add(i.id));
      }
      return next;
    });
  }, []);

  const handleSelectAllMatching = useCallback(async () => {
    try {
      const { filter: f, sort: s } = latestRef.current;
      const res = await api.selectAllIds(f, s);
      setSelectedIds(new Set(res.ids));
      setSelectedAllBytes(res.totalSizeBytes);
      notify(`已全选当前筛选的全部 ${res.totalCount.toLocaleString()} 项`);
    } catch (err) {
      notify(err instanceof Error ? err.message : '全选失败');
    }
  }, [notify]);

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

  // Global keyboard shortcuts registered once for the app lifetime.
  useEffect(() => {
    const onKeyDown = (e: KeyboardEvent) => {
      const target = e.target as HTMLElement | null;
      const isInput =
        target && (target.tagName === 'INPUT' || target.tagName === 'TEXTAREA' || target.tagName === 'SELECT');

      if (e.key === 'F5') {
        e.preventDefault();
        void handleRefreshAll();
        return;
      }

      const { modalMode: activeModal, inspectedItem: activeInspected, selectedIds: activeSelected } = latestRef.current;

      if (e.key === 'Escape') {
        if (activeModal) setModalMode(null);
        else if (activeInspected) setInspectedItem(null);
        else if (activeSelected.size > 0) {
          setSelectedIds(new Set());
          setSelectedAllBytes(null);
        }
        return;
      }

      if (isInput || activeModal) return;

      if (e.key === '/') {
        e.preventDefault();
        searchInputRef.current?.focus();
      } else if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'a') {
        e.preventDefault();
        handleToggleSelectAllPage();
      } else if (e.key === 'Delete' && activeSelected.size > 0) {
        e.preventDefault();
        setModalMode({ type: 'delete', ids: Array.from(activeSelected) });
      }
    };

    window.addEventListener('keydown', onKeyDown);
    return () => window.removeEventListener('keydown', onKeyDown);
  }, [handleRefreshAll, handleToggleSelectAllPage]);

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

  const toggleVolume = useCallback(
    (volumeRoot: string) => {
      const curFilter = latestRef.current.filter;
      const cur = new Set(curFilter.volumes ?? []);
      if (cur.has(volumeRoot)) cur.delete(volumeRoot);
      else cur.add(volumeRoot);
      updateFilter({ ...curFilter, volumes: cur.size > 0 ? Array.from(cur) : undefined });
    },
    [updateFilter]
  );

  const toggleSid = useCallback(
    (sid: string) => {
      const curFilter = latestRef.current.filter;
      const cur = new Set(curFilter.sids ?? []);
      if (cur.has(sid)) cur.delete(sid);
      else cur.add(sid);
      updateFilter({ ...curFilter, sids: cur.size > 0 ? Array.from(cur) : undefined });
    },
    [updateFilter]
  );

  const handleSelectVolume = useCallback(
    (vol: string) => {
      updateFilter({ ...latestRef.current.filter, volumes: [vol] });
    },
    [updateFilter]
  );

  const handleSelectSid = useCallback(
    (sid: string) => {
      updateFilter({ ...latestRef.current.filter, sids: [sid] });
    },
    [updateFilter]
  );

  const handleSelectExtension = useCallback(
    (ext: string) => {
      updateFilter({ ...latestRef.current.filter, includeExtensions: [ext] });
    },
    [updateFilter]
  );

  const applyAgeFilter = useCallback(
    (ageKey: string) => {
      const now = new Date();
      const daysAgoIso = (d: number) => new Date(now.getTime() - d * 86400_000).toISOString();
      const base: ItemFilter = {
        ...latestRef.current.filter,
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
    },
    [updateFilter]
  );

  const handleQuickColumnSort = useCallback(
    (field: string, shiftKey: boolean) => {
      const curSort = latestRef.current.sort;
      const existingIdx = curSort.findIndex((s) => s.field.toLowerCase() === field.toLowerCase());
      if (shiftKey) {
        if (existingIdx >= 0) {
          const next = curSort.map((s, i) =>
            i === existingIdx ? { ...s, direction: s.direction === 'asc' ? ('desc' as const) : ('asc' as const) } : s
          );
          updateSort(next);
        } else {
          updateSort([...curSort, { field, direction: 'desc' }]);
        }
      } else {
        if (existingIdx === 0 && curSort.length === 1) {
          updateSort([{ field, direction: curSort[0].direction === 'asc' ? 'desc' : 'asc' }]);
        } else {
          updateSort([{ field, direction: field === 'originalName' || field === 'originalPath' ? 'asc' : 'desc' }]);
        }
      }
    },
    [updateSort]
  );

  const handleApplyPreset = useCallback(
    (preset: PresetDefinition) => {
      setFilter(preset.filter ?? {});
      setSort(preset.sort?.length ? preset.sort : DEFAULT_SORT);
      setActivePresetId(preset.id);
      setPage(1);
      notify(`已应用方案：${preset.name}`);
    },
    [notify]
  );

  const handleDeletePreset = useCallback(
    async (preset: PresetDefinition) => {
      try {
        await api.deletePreset(preset.id);
        setPresets((prev) => prev.filter((p) => p.id !== preset.id));
        setActivePresetId((prev) => (prev === preset.id ? null : prev));
        notify(`已删除自定义方案：${preset.name}`);
      } catch (err) {
        notify(err instanceof Error ? err.message : '删除方案失败');
      }
    },
    [notify]
  );

  const handleItemMeasured = useCallback((itemId: string, actualBytes: number, childCount: number) => {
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
  }, []);

  const handleExport = useCallback(
    async (format: 'csv' | 'json') => {
      try {
        const { filter: f, sort: s } = latestRef.current;
        await api.exportItems(format, f, s);
        notify(`已导出当前筛选结果为 ${format.toUpperCase()}`);
      } catch (err) {
        notify(err instanceof Error ? err.message : '导出失败');
      }
    },
    [notify]
  );

  const handleRequestElevate = useCallback(() => {
    const ov = latestRef.current.overview;
    if (!ov) return;
    if (ov.isAdministrator) {
      notify('当前已经以管理员权限运行');
      return;
    }
    if (!ov.canElevateRestart) {
      notify('当前进程未使用默认命令行 Wrapper 启动，无法自动提权重启');
      return;
    }
    setModalMode({ type: 'elevating', previousInstanceId: ov.instanceId });
  }, [notify]);

  const handleElevationReconnected = useCallback(
    async (status: SystemStatus) => {
      setModalMode(null);
      setDismissRestrictionBanner(false);
      if (status.isAdministrator) {
        setLoadingOverview(true);
        try {
          const ov = await api.refreshScan();
          setOverview(ov);
          const { filter: f, sort: s, page: p, pageSize: ps } = latestRef.current;
          await runQuery(f, s, p, ps);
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
    [runQuery, loadOverview, notify]
  );

  // Stable UI callbacks so React.memo children skip unnecessary re-renders
  const handleToggleStats = useCallback(() => setShowStats((v) => !v), []);
  const handleOpenAuditLog = useCallback(() => setModalMode({ type: 'audit' }), []);
  const handleOpenShortcuts = useCallback(() => setModalMode({ type: 'shortcuts' }), []);
  const handleCreatePreset = useCallback(() => setModalMode({ type: 'preset', editing: null }), []);
  const handleEditPreset = useCallback((p: PresetDefinition) => setModalMode({ type: 'preset', editing: p }), []);
  const handleResetAll = useCallback(() => {
    setFilter({});
    setSort(DEFAULT_SORT);
    setActivePresetId(null);
    setPage(1);
    setSearchError(null);
  }, []);
  const handleQuickAnomalies = useCallback(() => {
    updateFilter({
      ...latestRef.current.filter,
      healthStatuses: ['orphan_i', 'orphan_r', 'corrupted_i']
    });
  }, [updateFilter]);
  const handleClearSelection = useCallback(() => {
    setSelectedIds(new Set());
    setSelectedAllBytes(null);
    lastSelectedIdxRef.current = null;
  }, []);
  const handleRestoreSelected = useCallback(() => {
    setModalMode({ type: 'restore', ids: Array.from(latestRef.current.selectedIds) });
  }, []);
  const handleExtractSelected = useCallback(() => {
    setModalMode({ type: 'extract', ids: Array.from(latestRef.current.selectedIds) });
  }, []);
  const handleDeleteSelected = useCallback(() => {
    setModalMode({ type: 'delete', ids: Array.from(latestRef.current.selectedIds) });
  }, []);
  const handleOpenOrphanCleanup = useCallback(() => setModalMode({ type: 'orphan_cleanup' }), []);
  const handleChangePageSize = useCallback((sz: number) => {
    setPageSize(sz);
    setPage(1);
  }, []);
  const handleCloseDrawer = useCallback(() => setInspectedItem(null), []);
  const handleDrawerRestore = useCallback((it: RecycleItem) => setModalMode({ type: 'restore', ids: [it.id] }), []);
  const handleDrawerExtract = useCallback((it: RecycleItem) => setModalMode({ type: 'extract', ids: [it.id] }), []);
  const handleDrawerDelete = useCallback((it: RecycleItem) => setModalMode({ type: 'delete', ids: [it.id] }), []);

  const canElevateRestart = Boolean(overview?.canElevateRestart);

  return (
    <div className="app-shell">
      <HeaderBar
        overview={overview}
        loading={loadingOverview}
        showStats={showStats}
        onToggleStats={handleToggleStats}
        onRefreshAll={handleRefreshAll}
        onOpenAuditLog={handleOpenAuditLog}
        onOpenShortcuts={handleOpenShortcuts}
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
          volumes={overview?.volumes ?? EMPTY_VOLUMES}
          userBins={overview?.userBins ?? EMPTY_USER_BINS}
          presets={presets}
          selectedVolumesList={filter.volumes}
          selectedSidsList={filter.sids}
          activePresetId={activePresetId}
          refreshingVolume={refreshingVolume}
          onToggleVolume={toggleVolume}
          onRefreshVolume={handleRefreshVolume}
          onToggleSid={toggleSid}
          onApplyPreset={handleApplyPreset}
          onCreatePreset={handleCreatePreset}
          onEditPreset={handleEditPreset}
          onDeletePreset={handleDeletePreset}
        />

        <main className="main-pane">
          {showStats && overview && (
            <StatsPanel
              stats={overview.stats}
              onSelectVolume={handleSelectVolume}
              onSelectSid={handleSelectSid}
              onSelectExtension={handleSelectExtension}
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
            onResetAll={handleResetAll}
            onSavePreset={handleCreatePreset}
            onQuickAnomalies={handleQuickAnomalies}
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
            onClearSelection={handleClearSelection}
            onRestoreSelected={handleRestoreSelected}
            onExtractSelected={handleExtractSelected}
            onDeleteSelected={handleDeleteSelected}
            onOpenOrphanCleanup={handleOpenOrphanCleanup}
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
            onChangePageSize={handleChangePageSize}
          />
        </main>

        {inspectedItem && (
          <DetailDrawer
            item={inspectedItem}
            canElevateRestart={canElevateRestart}
            onClose={handleCloseDrawer}
            onNotify={notify}
            onItemMeasured={handleItemMeasured}
            onActionRestore={handleDrawerRestore}
            onActionExtract={handleDrawerExtract}
            onActionDelete={handleDrawerDelete}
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
