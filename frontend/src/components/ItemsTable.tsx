import type { MouseEvent } from 'react';
import {
  AlertCircle,
  ArrowDown,
  ArrowUp,
  File,
  Folder,
  HelpCircle,
  Link2
} from 'lucide-react';
import type { RecycleItem, SortCriterion } from '../types';
import { formatBytes, formatDateTime, formatRelativeAge, healthLabel } from '../utils/format';

interface ItemsTableProps {
  items: RecycleItem[];
  loading: boolean;
  selectedIds: Set<string>;
  inspectedId: string | null;
  sort: SortCriterion[];
  page: number;
  pageSize: number;
  totalCount: number;
  totalPages: number;
  onToggleRowSelect: (itemId: string, idx: number, shiftKey: boolean) => void;
  onToggleSelectAllPage: () => void;
  onInspectItem: (item: RecycleItem) => void;
  onQuickColumnSort: (field: string, shiftKey: boolean) => void;
  onChangePage: (page: number) => void;
  onChangePageSize: (size: number) => void;
}

export function ItemsTable({
  items,
  loading,
  selectedIds,
  inspectedId,
  sort,
  page,
  pageSize,
  totalCount,
  totalPages,
  onToggleRowSelect,
  onToggleSelectAllPage,
  onInspectItem,
  onQuickColumnSort,
  onChangePage,
  onChangePageSize
}: ItemsTableProps) {
  const allPageSelected = items.length > 0 && items.every((i) => selectedIds.has(i.id));

  const renderSortIndicator = (field: string) => {
    const idx = sort.findIndex((s) => s.field.toLowerCase() === field.toLowerCase());
    if (idx < 0) return null;
    const crit = sort[idx];
    return (
      <span style={{ display: 'inline-flex', alignItems: 'center', marginLeft: 3, color: '#60a5fa' }}>
        {crit.direction === 'asc' ? <ArrowUp size={11} /> : <ArrowDown size={11} />}
        {sort.length > 1 && <span style={{ fontSize: 9 }}>{idx + 1}</span>}
      </span>
    );
  };

  const handleThClick = (field: string) => (e: MouseEvent) => {
    onQuickColumnSort(field, e.shiftKey);
  };

  return (
    <>
      <div className="table-wrap">
        <table className="data-table">
          <thead>
            <tr>
              <th style={{ width: 34, textAlign: 'center', cursor: 'default' }}>
                <input
                  type="checkbox"
                  checked={allPageSelected}
                  onChange={onToggleSelectAllPage}
                  title="全选/取消本页"
                />
              </th>
              <th style={{ width: 240 }} onClick={handleThClick('originalName')} title="点击排序，Shift+点击追加次级排序">
                原始名称 {renderSortIndicator('originalName')}
              </th>
              <th style={{ width: 92 }} onClick={handleThClick('healthStatus')}>
                原生状态 {renderSortIndicator('healthStatus')}
              </th>
              <th style={{ width: 105, textAlign: 'right' }} onClick={handleThClick('size')}>
                大小 {renderSortIndicator('size')}
              </th>
              <th style={{ width: 158 }} onClick={handleThClick('deletedAt')}>
                删除时间 {renderSortIndicator('deletedAt')}
              </th>
              <th style={{ width: 88 }} onClick={handleThClick('volume')}>
                卷 / FS {renderSortIndicator('volume')}
              </th>
              <th style={{ width: 148 }} onClick={handleThClick('user')}>
                用户 / SID {renderSortIndicator('user')}
              </th>
              <th onClick={handleThClick('originalPath')}>
                原始位置 {renderSortIndicator('originalPath')}
              </th>
              <th style={{ width: 112 }} onClick={handleThClick('recycleKey')}>
                $I / $R 键 {renderSortIndicator('recycleKey')}
              </th>
            </tr>
          </thead>
          <tbody>
            {items.length === 0 ? (
              <tr>
                <td colSpan={9}>
                  <div className="empty-state">
                    <AlertCircle size={24} />
                    <div>{loading ? '正在扫描与查询回收站数据...' : '当前筛选条件下没有匹配的回收站条目'}</div>
                  </div>
                </td>
              </tr>
            ) : (
              items.map((item, idx) => {
                const isSelected = selectedIds.has(item.id);
                const isInspected = inspectedId === item.id;
                return (
                  <tr
                    key={item.id}
                    className={`${isSelected ? 'selected' : ''} ${isInspected ? 'inspected' : ''}`}
                    onClick={(e) => {
                      if (e.shiftKey) {
                        onToggleRowSelect(item.id, idx, true);
                      } else {
                        onInspectItem(item);
                      }
                    }}
                  >
                    <td
                      style={{ textAlign: 'center' }}
                      onClick={(e) => {
                        e.stopPropagation();
                        onToggleRowSelect(item.id, idx, e.shiftKey);
                      }}
                    >
                      <input
                        type="checkbox"
                        checked={isSelected}
                        onChange={() => {}}
                        aria-label={`选择 ${item.originalName}`}
                      />
                    </td>
                    <td title={item.originalPath || item.originalName}>
                      <span style={{ display: 'inline-flex', alignItems: 'center', gap: 6, maxWidth: '100%' }}>
                        {item.entryType === 'directory' ? (
                          <Folder size={14} color="#fbbf24" style={{ flexShrink: 0 }} />
                        ) : item.entryType === 'file' ? (
                          <File size={14} color="#94a3b8" style={{ flexShrink: 0 }} />
                        ) : (
                          <HelpCircle size={14} color="#6c798a" style={{ flexShrink: 0 }} />
                        )}
                        <span style={{ overflow: 'hidden', textOverflow: 'ellipsis', fontWeight: 500 }}>
                          {item.originalName || `$R${item.recycleKey}`}
                        </span>
                        {item.isReparsePoint && (
                          <span title="重解析点 / 符号链接 / Junction" style={{ flexShrink: 0 }}>
                            <Link2 size={12} color="#c084fc" />
                          </span>
                        )}
                      </span>
                    </td>
                    <td>
                      <span className={`badge badge-${item.healthStatus}`} title={item.nativeMetadata?.parseError ?? ''}>
                        {healthLabel(item.healthStatus)}
                      </span>
                    </td>
                    <td className="mono" style={{ textAlign: 'right' }} title={`${item.sizeBytes.toLocaleString()} 字节`}>
                      {formatBytes(item.actualDiskSizeBytes ?? item.sizeBytes)}
                    </td>
                    <td
                      className="mono"
                      style={{ fontSize: 11.5, color: 'var(--text-secondary)' }}
                      title={formatRelativeAge(item.deletedAtUtc)}
                    >
                      {formatDateTime(item.deletedAtUtc)}
                    </td>
                    <td>
                      <span className="mono" style={{ fontWeight: 600 }}>
                        {item.volumeRoot.replace(/\\$/, '')}
                      </span>{' '}
                      <span className="fs-tag">{item.fileSystem || '?'}</span>
                    </td>
                    <td title={item.isSidResolved ? `${item.accountName}\n${item.sid}` : `未解析 SID: ${item.sid}`}>
                      {item.isSidResolved ? (
                        <span>{item.accountName}</span>
                      ) : (
                        <span className="mono" style={{ color: '#fbbf24', fontSize: 11.5 }}>
                          {item.sid}
                        </span>
                      )}
                    </td>
                    <td
                      className="mono"
                      style={{ fontSize: 11.5, color: 'var(--text-secondary)' }}
                      title={item.originalPath || '(无原始路径元数据)'}
                    >
                      {item.originalDirectory || item.originalPath || '-'}
                    </td>
                    <td className="mono" style={{ fontSize: 11.5, color: 'var(--text-muted)' }}>
                      {item.iFileVersion ? `v${item.iFileVersion} · ` : ''}
                      {item.recycleKey}
                    </td>
                  </tr>
                );
              })
            )}
          </tbody>
        </table>
      </div>

      {/* Pagination Bar */}
      <div className="pagination-bar">
        <div>
          第 <strong className="mono">{page}</strong> / <strong className="mono">{totalPages}</strong> 页 · 共{' '}
          <strong className="mono">{totalCount.toLocaleString()}</strong> 条
        </div>
        <div style={{ display: 'flex', alignItems: 'center', gap: 6 }}>
          <span>每页</span>
          <select
            className="select"
            value={pageSize}
            onChange={(e) => onChangePageSize(Number(e.target.value))}
          >
            {[50, 100, 200, 500].map((sz) => (
              <option key={sz} value={sz}>
                {sz} 条
              </option>
            ))}
          </select>
          <button className="btn btn-sm" disabled={page <= 1} onClick={() => onChangePage(1)}>
            首页
          </button>
          <button className="btn btn-sm" disabled={page <= 1} onClick={() => onChangePage(page - 1)}>
            上一页
          </button>
          <button className="btn btn-sm" disabled={page >= totalPages} onClick={() => onChangePage(page + 1)}>
            下一页
          </button>
          <button className="btn btn-sm" disabled={page >= totalPages} onClick={() => onChangePage(totalPages)}>
            末页
          </button>
        </div>
      </div>
    </>
  );
}
