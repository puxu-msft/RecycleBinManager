import { memo } from 'react';
import {
  CheckSquare,
  Download,
  FolderOutput,
  RotateCcw,
  Sparkles,
  Trash2,
  XSquare
} from 'lucide-react';
import { formatBytes } from '../utils/format';

interface BatchActionBarProps {
  selectedCount: number;
  selectedBytesEstimate: number | null;
  pageItemCount: number;
  totalMatchingCount: number;
  totalMatchingBytes: number;
  anomalyCount: number;
  onSelectPage: () => void;
  onSelectAllMatching: () => void;
  onClearSelection: () => void;
  onRestoreSelected: () => void;
  onExtractSelected: () => void;
  onDeleteSelected: () => void;
  onOpenOrphanCleanup: () => void;
  onExport: (format: 'csv' | 'json') => void;
}

export const BatchActionBar = memo(function BatchActionBar({
  selectedCount,
  selectedBytesEstimate,
  pageItemCount,
  totalMatchingCount,
  totalMatchingBytes,
  anomalyCount,
  onSelectPage,
  onSelectAllMatching,
  onClearSelection,
  onRestoreSelected,
  onExtractSelected,
  onDeleteSelected,
  onOpenOrphanCleanup,
  onExport
}: BatchActionBarProps) {
  return (
    <div className={`batch-bar ${selectedCount > 0 ? 'has-selection' : ''}`}>
      <div className="batch-left">
        <span style={{ fontSize: 12, color: 'var(--text-secondary)' }}>
          筛选匹配 <strong className="mono" style={{ color: 'var(--text-primary)' }}>{totalMatchingCount.toLocaleString()}</strong> 项
          {' '}({formatBytes(totalMatchingBytes)})
        </span>
        <span style={{ color: 'var(--border-strong)' }}>|</span>
        {selectedCount > 0 ? (
          <>
            <span style={{ fontSize: 12, color: '#93c5fd', fontWeight: 600 }}>
              已选 <span className="mono">{selectedCount.toLocaleString()}</span> 项
              {selectedBytesEstimate !== null && ` (${formatBytes(selectedBytesEstimate)})`}
            </span>
            <button className="btn btn-sm" onClick={onClearSelection} title="取消全部选择 (Esc)">
              <XSquare size={12} />
              取消选择
            </button>
          </>
        ) : (
          <span style={{ fontSize: 11.5, color: 'var(--text-muted)' }}>
            提示：勾选条目或按住 Shift 点击进行范围多选
          </span>
        )}
        <button className="btn btn-sm" onClick={onSelectPage} disabled={pageItemCount === 0}>
          <CheckSquare size={12} />
          全选本页 ({pageItemCount})
        </button>
        {totalMatchingCount > pageItemCount && (
          <button className="btn btn-sm" onClick={onSelectAllMatching}>
            全选全部筛选结果 ({totalMatchingCount.toLocaleString()})
          </button>
        )}
      </div>

      <div className="batch-right">
        <button
          className="btn btn-sm btn-primary"
          disabled={selectedCount === 0}
          onClick={onRestoreSelected}
          title="执行冲突预检并还原到原始路径"
        >
          <RotateCcw size={12} />
          批量还原
        </button>
        <button
          className="btn btn-sm"
          disabled={selectedCount === 0}
          onClick={onExtractSelected}
          title="将选中 $R 数据提取/复制到指定目录"
        >
          <FolderOutput size={12} />
          提取到目录
        </button>
        <button
          className="btn btn-sm btn-danger"
          disabled={selectedCount === 0}
          onClick={onDeleteSelected}
          title="彻底删除选中项的 $R 与 $I 文件 (Delete)"
        >
          <Trash2 size={12} />
          永久删除
        </button>

        <span style={{ color: 'var(--border-strong)' }}>|</span>

        <button
          className="btn btn-sm btn-amber"
          onClick={onOpenOrphanCleanup}
          disabled={anomalyCount === 0}
          title="按类型快捷清理孤立 $I、孤立 $R 或损坏 $I"
        >
          <Sparkles size={12} />
          孤立项清理 ({anomalyCount})
        </button>

        <button
          className="btn btn-sm"
          onClick={() => onExport('csv')}
          disabled={totalMatchingCount === 0}
          title="将当前筛选+排序结果导出为 UTF-8 BOM CSV"
        >
          <Download size={12} />
          CSV
        </button>
        <button
          className="btn btn-sm"
          onClick={() => onExport('json')}
          disabled={totalMatchingCount === 0}
          title="将当前筛选+排序结果导出为 JSON"
        >
          <Download size={12} />
          JSON
        </button>
      </div>
    </div>
  );
});
