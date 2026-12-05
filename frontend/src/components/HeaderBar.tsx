import { memo } from 'react';
import { BarChart3, Keyboard, RefreshCw, ScrollText, ShieldAlert, ShieldCheck, ShieldPlus, Trash2 } from 'lucide-react';
import type { OverviewResponse } from '../types';
import { formatBytes, formatDateTime } from '../utils/format';

interface HeaderBarProps {
  overview: OverviewResponse | null;
  loading: boolean;
  showStats: boolean;
  onToggleStats: () => void;
  onRefreshAll: () => void;
  onOpenAuditLog: () => void;
  onOpenShortcuts: () => void;
  onRequestElevate: () => void;
}

export const HeaderBar = memo(function HeaderBar({
  overview,
  loading,
  showStats,
  onToggleStats,
  onRefreshAll,
  onOpenAuditLog,
  onOpenShortcuts,
  onRequestElevate
}: HeaderBarProps) {
  const anomalyCount = overview
    ? overview.stats.orphanICount + overview.stats.orphanRCount + overview.stats.corruptedICount
    : 0;

  return (
    <header className="header-bar">
      <div className="header-left">
        <span className="brand-icon">
          <Trash2 size={17} />
        </span>
        <div>
          <div className="brand-title">RecycleBinManager</div>
          <div className="brand-sub">Windows 原生 $Recycle.Bin (per-FS / per-User) 高级管理器</div>
        </div>
      </div>

      <div className="header-metrics">
        {overview && (
          <>
            <span
              className={`metric-pill ${overview.isAdministrator ? 'ok' : 'warn'}`}
              title={
                overview.isAdministrator
                  ? `当前以管理员运行 (${overview.currentUser})`
                  : `当前以标准用户运行 (${overview.currentUser})，其他用户 SID 目录或受保护路径可能需要提权`
              }
            >
              {overview.isAdministrator ? <ShieldCheck size={13} /> : <ShieldAlert size={13} />}
              {overview.isAdministrator ? '管理员权限' : '标准权限'}
            </span>
            {!overview.isAdministrator && (
              <button
                className="btn btn-sm btn-amber"
                onClick={onRequestElevate}
                disabled={!overview.canElevateRestart}
                title={
                  overview.canElevateRestart
                    ? '通过命令行 Wrapper 触发 Windows UAC 以管理员身份重启服务（端口不变，自动重连）'
                    : '当前进程未使用默认命令行 Wrapper 启动（如传入了 --worker / --no-wrapper），不支持自动提权重启'
                }
              >
                <ShieldPlus size={13} />
                以管理员身份重启
              </button>
            )}
            <span className="metric-pill">
              总条目 <strong>{overview.stats.totalItems.toLocaleString()}</strong>
            </span>
            <span className="metric-pill">
              总占用 <strong>{formatBytes(overview.stats.totalSizeBytes)}</strong>
            </span>
            {anomalyCount > 0 && (
              <span className="metric-pill warn">
                孤立/异常 <strong>{anomalyCount}</strong>
              </span>
            )}
            <span className="metric-pill" title={`扫描时间: ${formatDateTime(overview.scannedAtUtc)} · 实例 ${overview.instanceId}`}>
              耗时 <strong>{overview.scanDurationMs} ms</strong>
            </span>
          </>
        )}
      </div>

      <div className="header-actions">
        <button className="btn" onClick={onOpenAuditLog} title="查看所有删除、还原、提取与提权操作审计记录">
          <ScrollText size={14} />
          审计日志
        </button>
        <button
          className={`btn btn-toggle ${showStats ? 'active' : ''}`}
          onClick={onToggleStats}
          title="显示或隐藏空间占用统计面板"
        >
          <BarChart3 size={14} />
          统计面板
        </button>
        <button className="btn" onClick={onOpenShortcuts} title="查看键盘快捷键">
          <Keyboard size={14} />
          快捷键
        </button>
        <button className="btn btn-primary" onClick={onRefreshAll} disabled={loading} title="重新扫描所有卷 (F5)">
          <RefreshCw size={14} className={loading ? 'spin' : ''} />
          {loading ? '扫描中...' : '全量刷新'}
        </button>
      </div>
    </header>
  );
});
