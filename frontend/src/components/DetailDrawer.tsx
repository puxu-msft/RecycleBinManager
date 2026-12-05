import { memo, useEffect, useRef, useState } from 'react';
import {
  AlertTriangle,
  Calculator,
  ChevronRight,
  Copy,
  Eye,
  File,
  Folder,
  FolderOutput,
  Link2,
  RotateCcw,
  ShieldPlus,
  Trash2,
  X
} from 'lucide-react';
import { ApiError, api, isAbortError } from '../api';
import type { DirectoryBrowseResponse, FilePreviewResponse, RecycleItem } from '../types';
import { copyToClipboard, formatBytes, formatDateTime, healthLabel } from '../utils/format';

interface DetailDrawerProps {
  item: RecycleItem;
  canElevateRestart: boolean;
  onClose: () => void;
  onNotify: (msg: string) => void;
  onItemMeasured: (itemId: string, actualBytes: number, childCount: number) => void;
  onActionRestore: (item: RecycleItem) => void;
  onActionExtract: (item: RecycleItem) => void;
  onActionDelete: (item: RecycleItem) => void;
  onRequestElevate: () => void;
}

export const DetailDrawer = memo(function DetailDrawer({
  item,
  canElevateRestart,
  onClose,
  onNotify,
  onItemMeasured,
  onActionRestore,
  onActionExtract,
  onActionDelete,
  onRequestElevate
}: DetailDrawerProps) {
  const [tab, setTab] = useState<'meta' | 'browse' | 'preview'>('meta');
  const [measuring, setMeasuring] = useState(false);
  const [measureNeedsElevation, setMeasureNeedsElevation] = useState(false);

  // Directory browse state
  const [browsePath, setBrowsePath] = useState('');
  const [browsePage, setBrowsePage] = useState(1);
  const [browseData, setBrowseData] = useState<DirectoryBrowseResponse | null>(null);
  const [browseError, setBrowseError] = useState<string | null>(null);
  const [browseNeedsElevation, setBrowseNeedsElevation] = useState(false);
  const [browseLoading, setBrowseLoading] = useState(false);

  // Preview state
  const [previewTargetRel, setPreviewTargetRel] = useState('');
  const [previewData, setPreviewData] = useState<FilePreviewResponse | null>(null);
  const [previewLoading, setPreviewLoading] = useState(false);

  const measureAbortRef = useRef<AbortController | null>(null);
  const activeItemIdRef = useRef(item.id);
  activeItemIdRef.current = item.id;

  useEffect(() => {
    measureAbortRef.current?.abort();
    setMeasuring(false);
    setTab('meta');
    setMeasureNeedsElevation(false);
    setBrowsePath('');
    setBrowsePage(1);
    setBrowseData(null);
    setBrowseError(null);
    setBrowseNeedsElevation(false);
    setPreviewTargetRel('');
    setPreviewData(null);
    return () => {
      measureAbortRef.current?.abort();
    };
  }, [item.id]);

  useEffect(() => {
    if (tab !== 'browse' || item.entryType !== 'directory') return;
    const controller = new AbortController();
    setBrowseLoading(true);
    setBrowseError(null);
    setBrowseNeedsElevation(false);
    api
      .browseDirectory(item.id, browsePath, browsePage, 100, controller.signal)
      .then((res) => {
        if (!controller.signal.aborted) setBrowseData(res);
      })
      .catch((err) => {
        if (!controller.signal.aborted && !isAbortError(err)) {
          setBrowseError(err instanceof Error ? err.message : '读取目录失败');
          setBrowseNeedsElevation(err instanceof ApiError && Boolean(err.requiresElevation));
        }
      })
      .finally(() => {
        if (!controller.signal.aborted) setBrowseLoading(false);
      });
    return () => {
      controller.abort();
    };
  }, [tab, item.id, item.entryType, browsePath, browsePage]);

  useEffect(() => {
    if (tab !== 'preview') return;
    if (item.entryType === 'directory' && !previewTargetRel) return;
    const controller = new AbortController();
    setPreviewLoading(true);
    api
      .previewFile(item.id, previewTargetRel, controller.signal)
      .then((res) => {
        if (!controller.signal.aborted) setPreviewData(res);
      })
      .catch((err) => {
        if (!controller.signal.aborted && !isAbortError(err)) {
          setPreviewData({
            itemId: item.id,
            relativePath: previewTargetRel,
            fileName: previewTargetRel || item.originalName,
            kind: 'error',
            fileSizeBytes: 0,
            truncated: false,
            message: err instanceof Error ? err.message : '预览加载失败',
            requiresElevation: err instanceof ApiError && Boolean(err.requiresElevation)
          });
        }
      })
      .finally(() => {
        if (!controller.signal.aborted) setPreviewLoading(false);
      });
    return () => {
      controller.abort();
    };
  }, [tab, item.id, item.entryType, item.originalName, previewTargetRel]);

  const handleCopy = async (label: string, val?: string | null) => {
    if (!val) return;
    const ok = await copyToClipboard(val);
    onNotify(ok ? `已复制${label}` : '复制失败');
  };

  const handleMeasure = async () => {
    const targetItemId = item.id;
    measureAbortRef.current?.abort();
    const controller = new AbortController();
    measureAbortRef.current = controller;

    setMeasuring(true);
    setMeasureNeedsElevation(false);
    try {
      const res = await api.measureDiskUsage(targetItemId, controller.signal);
      if (controller.signal.aborted || activeItemIdRef.current !== targetItemId) return;
      onItemMeasured(targetItemId, res.actualDiskSizeBytes, res.childItemCount);
      onNotify(
        `实际占用 ${formatBytes(res.actualDiskSizeBytes)}，共 ${res.childItemCount} 个子项` +
          (res.reparsePointSkippedCount > 0 ? `（跳过 ${res.reparsePointSkippedCount} 个重解析点）` : '')
      );
    } catch (err) {
      if (isAbortError(err) || activeItemIdRef.current !== targetItemId) return;
      if (err instanceof ApiError && err.requiresElevation) {
        setMeasureNeedsElevation(true);
      }
      onNotify(err instanceof Error ? err.message : '测量失败');
    } finally {
      if (measureAbortRef.current === controller) {
        setMeasuring(false);
      }
    }
  };

  const breadcrumbs = browsePath ? browsePath.split('/').filter(Boolean) : [];

  return (
    <aside className="detail-drawer">
      <div className="drawer-header">
        <div style={{ minWidth: 0 }}>
          <div
            style={{
              fontWeight: 700,
              fontSize: 13.5,
              overflow: 'hidden',
              textOverflow: 'ellipsis',
              whiteSpace: 'nowrap'
            }}
            title={item.originalName}
          >
            {item.originalName || `$R${item.recycleKey}`}
          </div>
          <div style={{ display: 'flex', alignItems: 'center', gap: 6, marginTop: 3 }}>
            <span className={`badge badge-${item.healthStatus}`}>{healthLabel(item.healthStatus)}</span>
            <span className="fs-tag">{item.entryType === 'directory' ? '目录' : item.entryType === 'file' ? '文件' : '未知'}</span>
            {item.iFileVersion && <span className="fs-tag">$I v{item.iFileVersion}</span>}
          </div>
        </div>
        <button className="btn-icon" onClick={onClose} title="关闭详情 (Esc)">
          <X size={16} />
        </button>
      </div>

      {/* Quick single-item actions */}
      <div style={{ display: 'flex', gap: 6, padding: '8px 12px', borderBottom: '1px solid var(--border)' }}>
        <button
          className="btn btn-sm btn-primary"
          disabled={item.healthStatus !== 'normal'}
          onClick={() => onActionRestore(item)}
        >
          <RotateCcw size={12} />
          还原
        </button>
        <button
          className="btn btn-sm"
          disabled={!item.hasRFile}
          onClick={() => onActionExtract(item)}
        >
          <FolderOutput size={12} />
          提取
        </button>
        <button className="btn btn-sm btn-danger" onClick={() => onActionDelete(item)}>
          <Trash2 size={12} />
          永久删除
        </button>
      </div>

      {/* Tabs */}
      <div className="drawer-tabs">
        <button className={`drawer-tab ${tab === 'meta' ? 'active' : ''}`} onClick={() => setTab('meta')}>
          原生元数据
        </button>
        {item.entryType === 'directory' && item.hasRFile && (
          <button className={`drawer-tab ${tab === 'browse' ? 'active' : ''}`} onClick={() => setTab('browse')}>
            目录内容浏览
          </button>
        )}
        {item.hasRFile && (
          <button
            className={`drawer-tab ${tab === 'preview' ? 'active' : ''}`}
            onClick={() => setTab('preview')}
          >
            <Eye size={12} style={{ marginRight: 4, verticalAlign: '-2px' }} />
            只读预览
          </button>
        )}
      </div>

      <div className="drawer-body">
        {tab === 'meta' && (
          <>
            {item.nativeMetadata && !item.nativeMetadata.isValid && (
              <div className="error-banner">
                <AlertTriangle size={14} />
                <span>$I 解析异常: {item.nativeMetadata.parseError}</span>
              </div>
            )}

            {measureNeedsElevation && (
              <div className="elevation-inline-alert">
                <span>计算磁盘占用时权限不足，需管理员权限访问。</span>
                {canElevateRestart && (
                  <button className="btn btn-sm btn-amber" onClick={onRequestElevate}>
                    <ShieldPlus size={12} />
                    以管理员身份重启
                  </button>
                )}
              </div>
            )}

            {item.entryType === 'directory' && item.hasRFile && (
              <div
                style={{
                  display: 'flex',
                  alignItems: 'center',
                  justifyContent: 'space-between',
                  padding: '8px 10px',
                  background: 'var(--bg-elevated)',
                  border: '1px solid var(--border)',
                  borderRadius: 6
                }}
              >
                <div style={{ fontSize: 12 }}>
                  <div>
                    实际磁盘占用:{' '}
                    <strong className="mono">
                      {item.actualDiskSizeBytes !== null && item.actualDiskSizeBytes !== undefined
                        ? formatBytes(item.actualDiskSizeBytes)
                        : '未计算'}
                    </strong>
                  </div>
                  {item.childItemCount !== null && item.childItemCount !== undefined && (
                    <div style={{ color: 'var(--text-secondary)', fontSize: 11 }}>
                      包含 <span className="mono">{item.childItemCount.toLocaleString()}</span> 个子文件/子目录
                    </div>
                  )}
                </div>
                <button className="btn btn-sm" onClick={handleMeasure} disabled={measuring}>
                  <Calculator size={12} />
                  {measuring ? '计算中...' : '实时计算占用'}
                </button>
              </div>
            )}

            <table className="kv-table">
              <tbody>
                <tr>
                  <td>原始路径</td>
                  <td className="kv-val mono">
                    {item.originalPath || <span style={{ color: 'var(--text-muted)' }}>(缺失)</span>}
                    {item.originalPath && (
                      <button
                        className="btn-icon"
                        style={{ marginLeft: 4 }}
                        onClick={() => handleCopy('原始路径', item.originalPath)}
                        title="复制原始路径"
                      >
                        <Copy size={11} />
                      </button>
                    )}
                  </td>
                </tr>
                <tr>
                  <td>$I 记录体积</td>
                  <td className="kv-val mono">
                    {formatBytes(item.sizeBytes)} ({item.sizeBytes.toLocaleString()} B)
                  </td>
                </tr>
                <tr>
                  <td>删除时间 (本地)</td>
                  <td className="kv-val mono">{formatDateTime(item.deletedAtUtc)}</td>
                </tr>
                <tr>
                  <td>FILETIME (UTC)</td>
                  <td className="kv-val mono">
                    {item.nativeMetadata?.rawDeletionFileTime
                      ? `${item.nativeMetadata.rawDeletionFileTime} (${item.deletedAtUtc ?? '-'})`
                      : '-'}
                  </td>
                </tr>
                <tr>
                  <td>卷 / 文件系统</td>
                  <td className="kv-val mono">
                    {item.volumeRoot} ({item.fileSystem || '未知'})
                  </td>
                </tr>
                <tr>
                  <td>所属用户</td>
                  <td className="kv-val">
                    {item.isSidResolved ? (
                      <span>{item.accountName}</span>
                    ) : (
                      <span style={{ color: '#fbbf24' }}>未解析的孤立/历史 SID</span>
                    )}
                  </td>
                </tr>
                <tr>
                  <td>用户 SID</td>
                  <td className="kv-val mono">
                    {item.sid}
                    <button
                      className="btn-icon"
                      style={{ marginLeft: 4 }}
                      onClick={() => handleCopy('SID', item.sid)}
                    >
                      <Copy size={11} />
                    </button>
                  </td>
                </tr>
                <tr>
                  <td>$I / $R 配对键</td>
                  <td className="kv-val mono">{item.recycleKey}</td>
                </tr>
                <tr>
                  <td>$I 版本 / 字节</td>
                  <td className="kv-val mono">
                    {item.nativeMetadata
                      ? `header=${item.nativeMetadata.rawHeader} (${item.nativeMetadata.fileByteLength} B)`
                      : '无 $I 文件'}
                  </td>
                </tr>
                <tr>
                  <td>$I 磁盘路径</td>
                  <td className="kv-val mono">
                    {item.iFilePath ?? '-'}
                    {item.iFilePath && (
                      <button
                        className="btn-icon"
                        style={{ marginLeft: 4 }}
                        onClick={() => handleCopy('$I 路径', item.iFilePath)}
                      >
                        <Copy size={11} />
                      </button>
                    )}
                  </td>
                </tr>
                <tr>
                  <td>$R 磁盘路径</td>
                  <td className="kv-val mono">
                    {item.rFilePath ?? '-'}
                    {item.rFilePath && (
                      <button
                        className="btn-icon"
                        style={{ marginLeft: 4 }}
                        onClick={() => handleCopy('$R 路径', item.rFilePath)}
                      >
                        <Copy size={11} />
                      </button>
                    )}
                  </td>
                </tr>
                <tr>
                  <td>重解析点标记</td>
                  <td className="kv-val">{item.isReparsePoint ? '是（符号链接 / Junction，删除时绝不穿透目标）' : '否'}</td>
                </tr>
                <tr>
                  <td>内部索引 ID</td>
                  <td className="kv-val mono" style={{ color: 'var(--text-muted)' }}>
                    {item.id}
                  </td>
                </tr>
              </tbody>
            </table>
          </>
        )}

        {tab === 'browse' && (
          <>
            {/* Breadcrumb */}
            <div style={{ display: 'flex', alignItems: 'center', flexWrap: 'wrap', gap: 4, fontSize: 12 }}>
              <button
                className="btn btn-sm"
                onClick={() => {
                  setBrowsePath('');
                  setBrowsePage(1);
                }}
              >
                根目录
              </button>
              {breadcrumbs.map((seg, i) => {
                const targetPath = breadcrumbs.slice(0, i + 1).join('/');
                return (
                  <span key={targetPath} style={{ display: 'inline-flex', alignItems: 'center', gap: 4 }}>
                    <ChevronRight size={12} color="var(--text-muted)" />
                    <button
                      className="btn btn-sm"
                      onClick={() => {
                        setBrowsePath(targetPath);
                        setBrowsePage(1);
                      }}
                    >
                      {seg}
                    </button>
                  </span>
                );
              })}
            </div>

            {browseError && (
              <div className="error-banner" style={{ flexDirection: 'column', alignItems: 'flex-start' }}>
                <div style={{ display: 'flex', alignItems: 'center', gap: 6 }}>
                  <AlertTriangle size={14} />
                  <span>{browseError}</span>
                </div>
                {browseNeedsElevation && (
                  <div style={{ display: 'flex', alignItems: 'center', gap: 8, marginTop: 4 }}>
                    <span style={{ color: '#fcd34d' }}>当前标准权限无法读取该目录。</span>
                    {canElevateRestart && (
                      <button className="btn btn-sm btn-amber" onClick={onRequestElevate}>
                        <ShieldPlus size={12} />
                        以管理员身份重启
                      </button>
                    )}
                  </div>
                )}
              </div>
            )}

            {browseLoading ? (
              <div style={{ color: 'var(--text-muted)', padding: 16 }}>加载目录内容...</div>
            ) : browseData && browseData.entries.length === 0 ? (
              <div style={{ color: 'var(--text-muted)', padding: 16 }}>该目录为空</div>
            ) : (
              browseData && (
                <>
                  <div className="result-list" style={{ maxHeight: 460 }}>
                    {browseData.entries.map((entry) => (
                      <div
                        key={entry.relativePath}
                        className="result-row"
                        style={{ cursor: entry.isReparsePoint ? 'not-allowed' : 'pointer' }}
                        onClick={() => {
                          if (entry.isReparsePoint) {
                            onNotify('安全限制：禁止展开或读取符号链接/重解析点');
                            return;
                          }
                          if (entry.isDirectory) {
                            setBrowsePath(entry.relativePath);
                            setBrowsePage(1);
                          } else {
                            setPreviewTargetRel(entry.relativePath);
                            setTab('preview');
                          }
                        }}
                      >
                        <span style={{ display: 'inline-flex', alignItems: 'center', gap: 6, minWidth: 0 }}>
                          {entry.isDirectory ? (
                            <Folder size={13} color="#fbbf24" style={{ flexShrink: 0 }} />
                          ) : (
                            <File size={13} color="#94a3b8" style={{ flexShrink: 0 }} />
                          )}
                          <span style={{ overflow: 'hidden', textOverflow: 'ellipsis' }}>{entry.name}</span>
                          {entry.isReparsePoint && (
                            <span title="重解析点（禁止穿透）">
                              <Link2 size={11} color="#c084fc" />
                            </span>
                          )}
                        </span>
                        <span className="mono" style={{ fontSize: 11, color: 'var(--text-secondary)', flexShrink: 0 }}>
                          {entry.isDirectory ? '目录' : formatBytes(entry.sizeBytes)}
                        </span>
                      </div>
                    ))}
                  </div>
                  <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', fontSize: 11.5, color: 'var(--text-secondary)' }}>
                    <span>共 {browseData.totalEntries} 项</span>
                    <div style={{ display: 'flex', gap: 6 }}>
                      <button
                        className="btn btn-sm"
                        disabled={browsePage <= 1}
                        onClick={() => setBrowsePage((p) => p - 1)}
                      >
                        上一页
                      </button>
                      <button
                        className="btn btn-sm"
                        disabled={!browseData.hasMore}
                        onClick={() => setBrowsePage((p) => p + 1)}
                      >
                        下一页
                      </button>
                    </div>
                  </div>
                </>
              )
            )}
          </>
        )}

        {tab === 'preview' && (
          <>
            {item.entryType === 'directory' && !previewTargetRel ? (
              <div style={{ color: 'var(--text-muted)', padding: 12 }}>
                请先在「目录内容浏览」标签中点击要预览的子文件。
              </div>
            ) : previewLoading ? (
              <div style={{ color: 'var(--text-muted)', padding: 12 }}>正在加载预览...</div>
            ) : previewData ? (
              <>
                <div style={{ display: 'flex', justifyContent: 'space-between', fontSize: 11.5, color: 'var(--text-secondary)' }}>
                  <span className="mono">{previewData.fileName}</span>
                  <span className="mono">{formatBytes(previewData.fileSizeBytes)}</span>
                </div>

                {previewData.truncated && (
                  <div className="metric-pill warn" style={{ borderRadius: 5 }}>
                    文件大于 256 KB，仅展示前 256 KB 内容（截断保护）
                  </div>
                )}

                {previewData.kind === 'text' && (
                  <pre className="preview-code">{previewData.content ?? ''}</pre>
                )}

                {previewData.kind === 'image' && previewData.imageUrl && (
                  <div className="preview-image-box">
                    <img src={previewData.imageUrl} alt={previewData.fileName} />
                  </div>
                )}

                {(previewData.kind === 'binary' ||
                  previewData.kind === 'unsupported' ||
                  previewData.kind === 'error') && (
                  <div
                    style={{
                      padding: 16,
                      borderRadius: 6,
                      background: 'var(--bg-elevated)',
                      border: '1px solid var(--border)',
                      color: 'var(--text-secondary)',
                      display: 'flex',
                      flexDirection: 'column',
                      gap: 10
                    }}
                  >
                    <div>{previewData.message ?? '不支持预览此文件。'}</div>
                    {previewData.requiresElevation && (
                      <div className="elevation-inline-alert">
                        <span>当前标准权限不足以读取该文件，请提权后重试。</span>
                        {canElevateRestart && (
                          <button className="btn btn-sm btn-amber" onClick={onRequestElevate}>
                            <ShieldPlus size={12} />
                            以管理员身份重启
                          </button>
                        )}
                      </div>
                    )}
                  </div>
                )}
              </>
            ) : null}
          </>
        )}
      </div>
    </aside>
  );
});
