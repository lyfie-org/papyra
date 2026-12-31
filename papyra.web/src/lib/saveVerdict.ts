import { queueOwner } from './queueOwner';

export const SAVE_TIMEOUT_MS = 8_000;
export const REPLAY_TIMEOUT_MS = 60_000;

export type Verdict =
  | { kind: 'saved' }
  | { kind: 'away' }
  | { kind: 'signedOut' }
  | { kind: 'later' }
  | { kind: 'refused'; status: number; reason: string | null };

const REFUSED = new Set([400, 404, 410, 413, 422]);

export async function judge(res: Response): Promise<Verdict> {
  if (res.ok) return { kind: 'saved' };
  if (!navigator.onLine || res.status === 502 || res.status === 503 || res.status === 504 || res.status === 429) return { kind: 'away' };
  if (res.status === 401 || res.status === 403) return { kind: 'signedOut' };
  if (!REFUSED.has(res.status)) return { kind: 'later' };
  const type = res.headers.get('Content-Type') ?? '';
  const foreign = type !== '' && !type.includes('json');
  if (foreign && (res.status === 404 || res.status === 410)) return { kind: 'away' };
  const data = (await res.clone().json().catch(() => null)) as { error?: unknown } | null;
  return { kind: 'refused', status: res.status, reason: typeof data?.error === 'string' ? data.error : null };
}

export async function currentAccount(): Promise<'same' | 'other' | 'away' | 'signedOut'> {
  try {
    const res = await fetch('/api/auth/me', { cache: 'no-store' });
    if (res.headers.get('X-Papyra-Cache') === 'hit') return 'away';
    if (res.status === 401 || res.status === 403) return 'signedOut';
    if (!res.ok) return 'away';
    const { id } = (await res.json()) as { id?: number };
    return String(id) === queueOwner() ? 'same' : 'other';
  } catch {
    return 'away';
  }
}
