import type { ItemHealthStatus } from '../types';

export function formatBytes(bytes: number | null | undefined): string {
  if (bytes === null || bytes === undefined || Number.isNaN(bytes)) return '-';
  if (bytes === 0) return '0 B';
  const sign = bytes < 0 ? '-' : '';
  const abs = Math.abs(bytes);
  const units = ['B', 'KB', 'MB', 'GB', 'TB', 'PB'];
  const idx = Math.min(Math.floor(Math.log(abs) / Math.log(1024)), units.length - 1);
  const val = abs / Math.pow(1024, idx);
  return `${sign}${idx === 0 ? val.toFixed(0) : val >= 100 ? val.toFixed(1) : val.toFixed(2)} ${units[idx]}`;
}

export function formatDateTime(iso: string | null | undefined): string {
  if (!iso) return '-';
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return iso;
  const pad = (n: number) => String(n).padStart(2, '0');
  return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())} ${pad(d.getHours())}:${pad(d.getMinutes())}:${pad(d.getSeconds())}`;
}

export function formatRelativeAge(iso: string | null | undefined): string {
  if (!iso) return '';
  const ms = Date.now() - new Date(iso).getTime();
  if (Number.isNaN(ms) || ms < 0) return '';
  const mins = Math.floor(ms / 60000);
  if (mins < 60) return `${Math.max(1, mins)} 分钟前`;
  const hours = Math.floor(mins / 60);
  if (hours < 24) return `${hours} 小时前`;
  const days = Math.floor(hours / 24);
  if (days < 365) return `${days} 天前`;
  return `${(days / 365).toFixed(1)} 年前`;
}

export function healthLabel(status: ItemHealthStatus): string {
  switch (status) {
    case 'normal':
      return '正常';
    case 'orphan_i':
      return '孤立 $I';
    case 'orphan_r':
      return '孤立 $R';
    case 'corrupted_i':
      return '损坏 $I';
    default:
      return status;
  }
}

export const SORT_FIELD_LABELS: Record<string, string> = {
  deletedAt: '删除时间',
  size: '体积大小',
  originalName: '原始名称',
  originalPath: '原始路径',
  volume: '卷/盘符',
  user: '用户/SID',
  extension: '扩展名',
  entryType: '类型',
  healthStatus: '原生状态',
  recycleKey: '$I/$R 键',
  iVersion: '$I 版本'
};

export async function copyToClipboard(text: string): Promise<boolean> {
  try {
    await navigator.clipboard.writeText(text);
    return true;
  } catch {
    const el = document.createElement('textarea');
    el.value = text;
    document.body.appendChild(el);
    el.select();
    const ok = document.execCommand('copy');
    el.remove();
    return ok;
  }
}
