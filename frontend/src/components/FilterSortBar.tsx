import { memo, useState, type RefObject } from 'react';
import {
  AlertTriangle,
  ArrowDown,
  ArrowUp,
  BookmarkPlus,
  ChevronDown,
  ChevronUp,
  Plus,
  RotateCcw,
  Search,
  SlidersHorizontal,
  X
} from 'lucide-react';
import type { ItemFilter, SortCriterion } from '../types';
import { SORT_FIELD_LABELS } from '../utils/format';

interface FilterSortBarProps {
  filter: ItemFilter;
  sort: SortCriterion[];
  searchError: string | null;
  availableFileSystems: string[];
  searchInputRef: RefObject<HTMLInputElement | null>;
  onChangeFilter: (next: ItemFilter) => void;
  onChangeSort: (next: SortCriterion[]) => void;
  onResetAll: () => void;
  onSavePreset: () => void;
  onQuickAnomalies: () => void;
}

const SIZE_UNITS = [
  { label: 'B', mult: 1 },
  { label: 'KB', mult: 1024 },
  { label: 'MB', mult: 1024 * 1024 },
  { label: 'GB', mult: 1024 * 1024 * 1024 }
];

export const FilterSortBar = memo(function FilterSortBar({
  filter,
  sort,
  searchError,
  availableFileSystems,
  searchInputRef,
  onChangeFilter,
  onChangeSort,
  onResetAll,
  onSavePreset,
  onQuickAnomalies
}: FilterSortBarProps) {
  const [showAdvanced, setShowAdvanced] = useState(true);
  const [minUnit, setMinUnit] = useState(1024 * 1024);
  const [maxUnit, setMaxUnit] = useState(1024 * 1024);

  const toggleStringInList = (list: string[] | undefined, value: string): string[] | undefined => {
    const cur = new Set(list ?? []);
    if (cur.has(value)) cur.delete(value);
    else cur.add(value);
    return cur.size > 0 ? Array.from(cur) : undefined;
  };

  const toggleNumInList = (list: number[] | undefined, value: number): number[] | undefined => {
    const cur = new Set(list ?? []);
    if (cur.has(value)) cur.delete(value);
    else cur.add(value);
    return cur.size > 0 ? Array.from(cur) : undefined;
  };

  const parseExtInput = (raw: string): string[] | undefined => {
    const parts = raw
      .split(/[,;\s]+/)
      .map((s) => s.trim())
      .filter(Boolean);
    return parts.length > 0 ? parts : undefined;
  };

  const addSortLevel = () => {
    const used = new Set(sort.map((s) => s.field));
    const nextField =
      Object.keys(SORT_FIELD_LABELS).find((f) => !used.has(f)) ?? 'originalName';
    onChangeSort([...sort, { field: nextField, direction: 'asc' }]);
  };

  const updateSort = (idx: number, patch: Partial<SortCriterion>) => {
    const next = sort.map((s, i) => (i === idx ? { ...s, ...patch } : s));
    onChangeSort(next);
  };

  const moveSort = (idx: number, delta: -1 | 1) => {
    const target = idx + delta;
    if (target < 0 || target >= sort.length) return;
    const next = [...sort];
    [next[idx], next[target]] = [next[target], next[idx]];
    onChangeSort(next);
  };

  const removeSort = (idx: number) => {
    if (sort.length <= 1) return;
    onChangeSort(sort.filter((_, i) => i !== idx));
  };

  const minDisplay =
    filter.minSizeBytes !== undefined && filter.minSizeBytes !== null
      ? String(Number((filter.minSizeBytes / minUnit).toFixed(3)))
      : '';
  const maxDisplay =
    filter.maxSizeBytes !== undefined && filter.maxSizeBytes !== null
      ? String(Number((filter.maxSizeBytes / maxUnit).toFixed(3)))
      : '';

  return (
    <div className="filter-bar">
      {/* Row 1: Search + Quick status/type toggles + Actions */}
      <div className="filter-row">
        <div className={`search-group ${searchError ? 'error' : ''}`}>
          <Search size={14} color="var(--text-muted)" />
          <input
            ref={searchInputRef}
            value={filter.search ?? ''}
            onChange={(e) => onChangeFilter({ ...filter, search: e.target.value || undefined })}
            placeholder={
              filter.useRegex
                ? '输入正则表达式筛选，如 ^report_\\d{4}\\.(xlsx|csv)$ (快捷键 /)'
                : '搜索原始文件名、原路径、$I/$R 键或用户名... (快捷键 /)'
            }
          />
          {filter.search && (
            <button
              className="btn-icon"
              onClick={() => onChangeFilter({ ...filter, search: undefined })}
              title="清除搜索"
            >
              <X size={13} />
            </button>
          )}
          <select
            className="select"
            style={{ border: 'none', background: 'transparent', padding: '2px 4px' }}
            value={filter.searchTarget ?? 'all'}
            onChange={(e) =>
              onChangeFilter({
                ...filter,
                searchTarget: e.target.value as ItemFilter['searchTarget']
              })
            }
            title="搜索匹配目标字段"
          >
            <option value="all">全部字段</option>
            <option value="name">仅名称</option>
            <option value="path">仅原路径</option>
            <option value="recycleKey">$I/$R 键</option>
          </select>
          <button
            className={`btn btn-sm btn-toggle ${filter.useRegex ? 'active' : ''}`}
            onClick={() => onChangeFilter({ ...filter, useRegex: !filter.useRegex })}
            title="启用/关闭正则表达式"
          >
            .*
          </button>
          <button
            className={`btn btn-sm btn-toggle ${filter.caseSensitive ? 'active' : ''}`}
            onClick={() => onChangeFilter({ ...filter, caseSensitive: !filter.caseSensitive })}
            title="区分大小写"
          >
            Aa
          </button>
        </div>

        {/* Type chips */}
        <div className="chip-group" title="条目类型">
          <button
            className={`chip ${filter.entryTypes?.includes('file') ? 'active' : ''}`}
            onClick={() =>
              onChangeFilter({ ...filter, entryTypes: toggleStringInList(filter.entryTypes, 'file') })
            }
          >
            文件
          </button>
          <button
            className={`chip ${filter.entryTypes?.includes('directory') ? 'active' : ''}`}
            onClick={() =>
              onChangeFilter({
                ...filter,
                entryTypes: toggleStringInList(filter.entryTypes, 'directory')
              })
            }
          >
            目录
          </button>
        </div>

        {/* Health status chips */}
        <div className="chip-group" title="原生 $I / $R 配对状态">
          {(
            [
              ['normal', '正常'],
              ['orphan_i', '孤立$I'],
              ['orphan_r', '孤立$R'],
              ['corrupted_i', '损坏$I']
            ] as const
          ).map(([key, label]) => (
            <button
              key={key}
              className={`chip ${filter.healthStatuses?.includes(key) ? 'active' : ''}`}
              onClick={() =>
                onChangeFilter({
                  ...filter,
                  healthStatuses: toggleStringInList(filter.healthStatuses, key)
                })
              }
            >
              {label}
            </button>
          ))}
        </div>

        <button
          className={`btn btn-sm btn-toggle ${showAdvanced ? 'active' : ''}`}
          onClick={() => setShowAdvanced((v) => !v)}
        >
          <SlidersHorizontal size={13} />
          高级条件
          {showAdvanced ? <ChevronUp size={12} /> : <ChevronDown size={12} />}
        </button>

        <button className="btn btn-sm btn-amber" onClick={onQuickAnomalies} title="快捷筛选所有孤立与损坏条目">
          <AlertTriangle size={12} />
          定位异常项
        </button>

        <button className="btn btn-sm" onClick={onSavePreset} title="将当前筛选和排序保存为自定义方案">
          <BookmarkPlus size={13} />
          保存方案
        </button>

        <button className="btn btn-sm" onClick={onResetAll} title="清空所有筛选条件并恢复默认排序">
          <RotateCcw size={12} />
          重置
        </button>
      </div>

      {searchError && (
        <div className="error-banner">
          <AlertTriangle size={14} />
          <span>{searchError}</span>
        </div>
      )}

      {/* Row 2: Advanced Filters */}
      {showAdvanced && (
        <div className="filter-row" style={{ fontSize: 12 }}>
          {/* $I version */}
          <div className="chip-group" title="$I 元数据格式版本">
            <span style={{ fontSize: 11, color: 'var(--text-muted)', padding: '0 4px' }}>$I版本</span>
            {[1, 2].map((v) => (
              <button
                key={v}
                className={`chip ${filter.iVersions?.includes(v) ? 'active' : ''}`}
                onClick={() =>
                  onChangeFilter({ ...filter, iVersions: toggleNumInList(filter.iVersions, v) })
                }
              >
                v{v}
              </button>
            ))}
          </div>

          {/* FileSystem chips */}
          {availableFileSystems.length > 0 && (
            <div className="chip-group" title="按文件系统过滤">
              <span style={{ fontSize: 11, color: 'var(--text-muted)', padding: '0 4px' }}>FS</span>
              {availableFileSystems.map((fs) => (
                <button
                  key={fs}
                  className={`chip ${filter.fileSystems?.includes(fs) ? 'active' : ''}`}
                  onClick={() =>
                    onChangeFilter({
                      ...filter,
                      fileSystems: toggleStringInList(filter.fileSystems, fs)
                    })
                  }
                >
                  {fs}
                </button>
              ))}
            </div>
          )}

          {/* Include / Exclude extensions */}
          <input
            className="input"
            style={{ width: 138 }}
            placeholder="包含扩展名: .log,.zip"
            value={(filter.includeExtensions ?? []).join(',')}
            onChange={(e) =>
              onChangeFilter({ ...filter, includeExtensions: parseExtInput(e.target.value) })
            }
            title="多个扩展名用逗号分隔，例如 .log, .tmp"
          />
          <input
            className="input"
            style={{ width: 138 }}
            placeholder="排除扩展名: .tmp,.bak"
            value={(filter.excludeExtensions ?? []).join(',')}
            onChange={(e) =>
              onChangeFilter({ ...filter, excludeExtensions: parseExtInput(e.target.value) })
            }
            title="排除指定扩展名，逗号分隔"
          />

          {/* Size range */}
          <div style={{ display: 'inline-flex', alignItems: 'center', gap: 3 }}>
            <span style={{ color: 'var(--text-muted)', fontSize: 11 }}>大小</span>
            <input
              type="number"
              min={0}
              className="input"
              style={{ width: 68 }}
              placeholder="最小"
              value={minDisplay}
              onChange={(e) => {
                const v = e.target.value === '' ? null : Math.max(0, Math.round(Number(e.target.value) * minUnit));
                onChangeFilter({ ...filter, minSizeBytes: v });
              }}
            />
            <select
              className="select"
              value={minUnit}
              onChange={(e) => setMinUnit(Number(e.target.value))}
            >
              {SIZE_UNITS.map((u) => (
                <option key={u.label} value={u.mult}>
                  {u.label}
                </option>
              ))}
            </select>
            <span>~</span>
            <input
              type="number"
              min={0}
              className="input"
              style={{ width: 68 }}
              placeholder="最大"
              value={maxDisplay}
              onChange={(e) => {
                const v = e.target.value === '' ? null : Math.max(0, Math.round(Number(e.target.value) * maxUnit));
                onChangeFilter({ ...filter, maxSizeBytes: v });
              }}
            />
            <select
              className="select"
              value={maxUnit}
              onChange={(e) => setMaxUnit(Number(e.target.value))}
            >
              {SIZE_UNITS.map((u) => (
                <option key={u.label} value={u.mult}>
                  {u.label}
                </option>
              ))}
            </select>
          </div>

          {/* Date range */}
          <div style={{ display: 'inline-flex', alignItems: 'center', gap: 3 }}>
            <span style={{ color: 'var(--text-muted)', fontSize: 11 }}>删除时间</span>
            <input
              type="date"
              className="input"
              value={filter.deletedAfterUtc ? filter.deletedAfterUtc.slice(0, 10) : ''}
              onChange={(e) =>
                onChangeFilter({
                  ...filter,
                  deletedWithinDays: null,
                  deletedAfterUtc: e.target.value ? `${e.target.value}T00:00:00Z` : null
                })
              }
            />
            <span>~</span>
            <input
              type="date"
              className="input"
              value={filter.deletedBeforeUtc ? filter.deletedBeforeUtc.slice(0, 10) : ''}
              onChange={(e) =>
                onChangeFilter({
                  ...filter,
                  deletedOlderThanDays: null,
                  deletedBeforeUtc: e.target.value ? `${e.target.value}T23:59:59Z` : null
                })
              }
            />
            {(filter.deletedWithinDays || filter.deletedOlderThanDays) && (
              <span className="fs-tag" style={{ color: '#93c5fd' }}>
                {filter.deletedWithinDays
                  ? `近 ${filter.deletedWithinDays} 天`
                  : `超 ${filter.deletedOlderThanDays} 天`}
              </span>
            )}
          </div>
        </div>
      )}

      {/* Row 3: Multi-level Sort Builder */}
      <div className="filter-row">
        <span style={{ fontSize: 11.5, color: 'var(--text-muted)', fontWeight: 600 }}>多级排序:</span>
        {sort.map((s, idx) => (
          <div key={`${idx}-${s.field}`} className="sort-pill">
            <span className="mono" style={{ color: 'var(--text-muted)', fontSize: 10.5 }}>
              {idx + 1}.
            </span>
            <select
              className="select"
              style={{ border: 'none', background: 'transparent', padding: '1px 2px', fontSize: 11.5 }}
              value={s.field}
              onChange={(e) => updateSort(idx, { field: e.target.value })}
            >
              {Object.entries(SORT_FIELD_LABELS).map(([k, lbl]) => (
                <option key={k} value={k}>
                  {lbl}
                </option>
              ))}
            </select>
            <button
              className="btn-icon"
              title={s.direction === 'asc' ? '当前升序，点击切换降序' : '当前降序，点击切换升序'}
              onClick={() => updateSort(idx, { direction: s.direction === 'asc' ? 'desc' : 'asc' })}
            >
              {s.direction === 'asc' ? <ArrowUp size={12} color="#60a5fa" /> : <ArrowDown size={12} color="#60a5fa" />}
            </button>
            {idx > 0 && (
              <button className="btn-icon" title="提升排序优先级" onClick={() => moveSort(idx, -1)}>
                <ChevronUp size={11} />
              </button>
            )}
            {idx < sort.length - 1 && (
              <button className="btn-icon" title="降低排序优先级" onClick={() => moveSort(idx, 1)}>
                <ChevronDown size={11} />
              </button>
            )}
            {sort.length > 1 && (
              <button className="btn-icon" title="移除此排序条件" onClick={() => removeSort(idx)}>
                <X size={11} />
              </button>
            )}
          </div>
        ))}
        <button className="btn btn-sm" onClick={addSortLevel} title="增加次级排序条件">
          <Plus size={12} />
          添加排序级
        </button>
      </div>
    </div>
  );
});
