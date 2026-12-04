import type { StatBucket, StatsResponse } from '../types';
import { formatBytes } from '../utils/format';

interface StatsPanelProps {
  stats: StatsResponse;
  onSelectVolume: (volumeRoot: string) => void;
  onSelectSid: (sid: string) => void;
  onSelectExtension: (ext: string) => void;
  onSelectAge: (ageKey: string) => void;
}

function StatBucketList({
  buckets,
  maxBytes,
  onClick
}: {
  buckets: StatBucket[];
  maxBytes: number;
  onClick: (key: string) => void;
}) {
  if (buckets.length === 0) {
    return <div style={{ color: 'var(--text-muted)', fontSize: 11.5 }}>暂无数据</div>;
  }

  return (
    <>
      {buckets.map((b) => {
        const pct = maxBytes > 0 ? Math.max(2, Math.round((b.sizeBytes / maxBytes) * 100)) : b.count > 0 ? 10 : 0;
        return (
          <div
            key={b.key}
            className="stat-row"
            onClick={() => onClick(b.key)}
            title={`点击筛选: ${b.label}${b.subLabel ? ` (${b.subLabel})` : ''} · ${b.count} 项 · ${formatBytes(b.sizeBytes)}`}
          >
            <div className="stat-row-top">
              <span className="stat-row-label">
                {b.label}
                {b.subLabel && (
                  <span style={{ color: 'var(--text-muted)', marginLeft: 5, fontSize: 10.5 }}>{b.subLabel}</span>
                )}
              </span>
              <span className="stat-row-val">
                {b.count} · {formatBytes(b.sizeBytes)}
              </span>
            </div>
            <div className="stat-bar-track">
              <div className="stat-bar-fill" style={{ width: `${pct}%` }} />
            </div>
          </div>
        );
      })}
    </>
  );
}

export function StatsPanel({
  stats,
  onSelectVolume,
  onSelectSid,
  onSelectExtension,
  onSelectAge
}: StatsPanelProps) {
  const maxVol = Math.max(0, ...stats.byVolume.map((b) => b.sizeBytes));
  const maxUser = Math.max(0, ...stats.byUser.map((b) => b.sizeBytes));
  const maxExt = Math.max(0, ...stats.topExtensions.map((b) => b.sizeBytes));
  const maxAge = Math.max(0, ...stats.byAge.map((b) => b.sizeBytes));

  return (
    <section className="stats-panel">
      <div className="stat-card">
        <div className="stat-card-title">
          <span>按卷分布</span>
          <span className="mono">{stats.byVolume.length} 卷</span>
        </div>
        <StatBucketList buckets={stats.byVolume} maxBytes={maxVol} onClick={onSelectVolume} />
      </div>

      <div className="stat-card">
        <div className="stat-card-title">
          <span>按用户 / SID 分布</span>
          <span className="mono">{stats.byUser.length} 用户</span>
        </div>
        <StatBucketList buckets={stats.byUser} maxBytes={maxUser} onClick={onSelectSid} />
      </div>

      <div className="stat-card">
        <div className="stat-card-title">
          <span>扩展名 Top {stats.topExtensions.length}</span>
          <span className="mono">点击筛选</span>
        </div>
        <StatBucketList buckets={stats.topExtensions} maxBytes={maxExt} onClick={onSelectExtension} />
      </div>

      <div className="stat-card">
        <div className="stat-card-title">
          <span>删除时间分布</span>
          <span className="mono">{stats.totalItems} 项</span>
        </div>
        <StatBucketList buckets={stats.byAge} maxBytes={maxAge} onClick={onSelectAge} />
      </div>
    </section>
  );
}
