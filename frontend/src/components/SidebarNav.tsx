import { memo, useMemo } from 'react';
import {
  Bookmark,
  Edit3,
  HardDrive,
  Lock,
  Plus,
  RefreshCw,
  Trash2,
  User,
  UserX
} from 'lucide-react';
import type { PresetDefinition, UserBinInfo, VolumeInfo } from '../types';
import { formatBytes } from '../utils/format';

interface SidebarNavProps {
  volumes: VolumeInfo[];
  userBins: UserBinInfo[];
  presets: PresetDefinition[];
  selectedVolumesList?: string[];
  selectedSidsList?: string[];
  activePresetId: string | null;
  refreshingVolume: string | null;
  onToggleVolume: (volumeRoot: string) => void;
  onRefreshVolume: (volumeRoot: string) => void;
  onToggleSid: (sid: string) => void;
  onApplyPreset: (preset: PresetDefinition) => void;
  onCreatePreset: () => void;
  onEditPreset: (preset: PresetDefinition) => void;
  onDeletePreset: (preset: PresetDefinition) => void;
}

export const SidebarNav = memo(function SidebarNav({
  volumes,
  userBins,
  presets,
  selectedVolumesList,
  selectedSidsList,
  activePresetId,
  refreshingVolume,
  onToggleVolume,
  onRefreshVolume,
  onToggleSid,
  onApplyPreset,
  onCreatePreset,
  onEditPreset,
  onDeletePreset
}: SidebarNavProps) {
  const selectedVolumes = useMemo(
    () => new Set((selectedVolumesList ?? []).map((v) => v.toUpperCase())),
    [selectedVolumesList]
  );
  const selectedSids = useMemo(
    () => new Set((selectedSidsList ?? []).map((s) => s.toUpperCase())),
    [selectedSidsList]
  );

  // Aggregate user bins across volumes by SID only when userBins changes
  const usersList = useMemo(() => {
    const aggregatedUsers = new Map<
      string,
      {
        sid: string;
        accountName?: string | null;
        isResolved: boolean;
        itemCount: number;
        totalSizeBytes: number;
        accessibleCount: number;
        restrictedCount: number;
        errors: string[];
      }
    >();

    for (const bin of userBins) {
      const key = bin.sid.toUpperCase();
      const existing = aggregatedUsers.get(key);
      if (!existing) {
        aggregatedUsers.set(key, {
          sid: bin.sid,
          accountName: bin.accountName,
          isResolved: bin.isResolved,
          itemCount: bin.itemCount,
          totalSizeBytes: bin.totalSizeBytes,
          accessibleCount: bin.isAccessible ? 1 : 0,
          restrictedCount: bin.isAccessible ? 0 : 1,
          errors: bin.accessError ? [`${bin.volumeRoot}: ${bin.accessError}`] : []
        });
      } else {
        existing.itemCount += bin.itemCount;
        existing.totalSizeBytes += bin.totalSizeBytes;
        if (bin.isAccessible) existing.accessibleCount++;
        else existing.restrictedCount++;
        if (bin.accessError) existing.errors.push(`${bin.volumeRoot}: ${bin.accessError}`);
      }
    }

    return Array.from(aggregatedUsers.values()).sort(
      (a, b) => b.totalSizeBytes - a.totalSizeBytes || b.itemCount - a.itemCount
    );
  }, [userBins]);

  return (
    <aside className="sidebar">
      {/* Volumes section */}
      <div className="sidebar-section">
        <div className="sidebar-heading">
          <span>卷 / 文件系统 ({volumes.length})</span>
          {selectedVolumes.size > 0 && (
            <span style={{ color: 'var(--accent)', fontSize: 10 }}>已选 {selectedVolumes.size}</span>
          )}
        </div>
        {volumes.map((vol) => {
          const isActive = selectedVolumes.has(vol.rootPath.toUpperCase());
          const usedPct =
            vol.totalSizeBytes > 0
              ? Math.min(100, Math.round(((vol.totalSizeBytes - vol.availableFreeSpaceBytes) / vol.totalSizeBytes) * 100))
              : 0;
          return (
            <div
              key={vol.rootPath}
              className={`sidebar-item ${isActive ? 'active' : ''}`}
              onClick={() => onToggleVolume(vol.rootPath)}
              title={`${vol.recycleBinPath}\n可用空间: ${formatBytes(vol.availableFreeSpaceBytes)} / ${formatBytes(vol.totalSizeBytes)}${vol.accessError ? `\n错误: ${vol.accessError}` : ''}`}
            >
              <div className="sidebar-item-top">
                <span className="sidebar-item-title">
                  <HardDrive size={13} color={vol.recycleBinExists ? '#60a5fa' : '#6c798a'} />
                  <span className="mono">{vol.rootPath.replace(/\\$/, '')}</span>
                  {vol.volumeLabel && (
                    <span style={{ color: 'var(--text-secondary)', fontWeight: 400 }}>{vol.volumeLabel}</span>
                  )}
                </span>
                <div style={{ display: 'flex', alignItems: 'center', gap: 4 }}>
                  {vol.fileSystem && <span className="fs-tag">{vol.fileSystem}</span>}
                  <button
                    className="btn-icon"
                    title={`仅刷新卷 ${vol.rootPath}`}
                    onClick={(e) => {
                      e.stopPropagation();
                      onRefreshVolume(vol.rootPath);
                    }}
                  >
                    <RefreshCw size={11} className={refreshingVolume === vol.rootPath ? 'spin' : ''} />
                  </button>
                </div>
              </div>
              <div className="sidebar-item-sub">
                <span>
                  {!vol.isReady
                    ? '未就绪'
                    : !vol.recycleBinExists
                    ? '无 $Recycle.Bin'
                    : !vol.recycleBinAccessible
                    ? '权限受限'
                    : `${vol.itemCount.toLocaleString()} 项 · ${vol.userBinCount} SID`}
                </span>
                <span className="mono">{formatBytes(vol.totalRecycleSizeBytes)}</span>
              </div>
              {vol.isReady && vol.totalSizeBytes > 0 && (
                <div className="mini-progress">
                  <div className="mini-progress-bar" style={{ width: `${usedPct}%` }} />
                </div>
              )}
            </div>
          );
        })}
      </div>

      {/* Users / SIDs section */}
      <div className="sidebar-section">
        <div className="sidebar-heading">
          <span>用户 / SID ({usersList.length})</span>
          {selectedSids.size > 0 && (
            <span style={{ color: 'var(--accent)', fontSize: 10 }}>已选 {selectedSids.size}</span>
          )}
        </div>
        {usersList.length === 0 ? (
          <div style={{ fontSize: 11.5, color: 'var(--text-muted)', padding: '4px 6px' }}>暂无可枚举的 SID 目录</div>
        ) : (
          usersList.map((u) => {
            const isActive = selectedSids.has(u.sid.toUpperCase());
            return (
              <div
                key={u.sid}
                className={`sidebar-item ${isActive ? 'active' : ''}`}
                onClick={() => onToggleSid(u.sid)}
                title={`${u.accountName ?? '未解析孤立 SID'}\nSID: ${u.sid}${u.errors.length > 0 ? `\n受限卷:\n${u.errors.join('\n')}` : ''}`}
              >
                <div className="sidebar-item-top">
                  <span className="sidebar-item-title">
                    {u.isResolved ? (
                      <User size={13} color="#4ade80" />
                    ) : (
                      <UserX size={13} color="#fbbf24" />
                    )}
                    <span title={u.accountName ?? u.sid}>{u.accountName ?? '孤立/历史 SID'}</span>
                  </span>
                  {u.restrictedCount > 0 && (
                    <span title={u.errors.join('\n')}>
                      <Lock size={11} color="#fbbf24" />
                    </span>
                  )}
                </div>
                <div className="sidebar-item-sub">
                  <span className="mono" style={{ overflow: 'hidden', textOverflow: 'ellipsis' }}>
                    {u.sid}
                  </span>
                </div>
                <div className="sidebar-item-sub">
                  <span>{u.itemCount.toLocaleString()} 项</span>
                  <span className="mono">{formatBytes(u.totalSizeBytes)}</span>
                </div>
              </div>
            );
          })
        )}
      </div>

      {/* Presets section */}
      <div className="sidebar-section">
        <div className="sidebar-heading">
          <span>筛选与排序方案 ({presets.length})</span>
          <button className="btn-icon" title="保存当前筛选与排序为新方案" onClick={onCreatePreset}>
            <Plus size={13} />
          </button>
        </div>
        {presets.map((preset) => {
          const isActive = activePresetId === preset.id;
          return (
            <div
              key={preset.id}
              className={`sidebar-item ${isActive ? 'active' : ''}`}
              onClick={() => onApplyPreset(preset)}
              title={preset.description ?? preset.name}
            >
              <div className="sidebar-item-top">
                <span className="sidebar-item-title">
                  <Bookmark size={12} color={preset.isBuiltIn ? '#94a3b8' : '#60a5fa'} />
                  <span>{preset.name}</span>
                </span>
                {!preset.isBuiltIn && (
                  <div style={{ display: 'flex', gap: 2 }}>
                    <button
                      className="btn-icon"
                      title="更新/重命名此自定义方案"
                      onClick={(e) => {
                        e.stopPropagation();
                        onEditPreset(preset);
                      }}
                    >
                      <Edit3 size={11} />
                    </button>
                    <button
                      className="btn-icon"
                      title="删除此自定义方案"
                      onClick={(e) => {
                        e.stopPropagation();
                        onDeletePreset(preset);
                      }}
                    >
                      <Trash2 size={11} />
                    </button>
                  </div>
                )}
              </div>
              {preset.description && (
                <div className="sidebar-item-sub" style={{ display: 'block', overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' }}>
                  {preset.description}
                </div>
              )}
            </div>
          );
        })}
      </div>
    </aside>
  );
});
