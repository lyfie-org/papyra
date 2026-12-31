// The one seam every journal request goes through. Reads are plain fetches (the
// day you were writing offline is laid back over the server's copy); a write is
// a PUT online and a durable queue entry offline — the same promise the notes
// outbox makes: a disconnection never costs a keystroke.

import type {
  JournalEntry, JournalPatch, JournalPrefs, JournalPrefsPatch, JournalRange, JournalStats, JournalSummary, JournalTemplate, JournalToday,
} from '../types/journal';
import {
  dropJournalText, pendingJournalWrite, pendingJournalWrites, queueJournalWrite, refuseJournalWrite,
  settleJournalWrite, writtenElsewhere, type JournalWriteEntry,
} from './outbox';
import { mergeJournalWrite } from './outboxMerge';
import { inTurn } from './inTurn';
import { currentAccount, judge, REPLAY_TIMEOUT_MS, SAVE_TIMEOUT_MS, type Verdict } from './saveVerdict';
import { getSyncState, refreshPending, setSync } from './syncStatus';
import { uuid } from './uuid';

/** A real API refusal (not "can't reach the server"): the caller's problem. */
export class JournalError extends Error {
  readonly status: number;
  readonly code: string | null;
  constructor(status: number, code: string | null, message: string) {
    super(message);
    this.name = 'JournalError';
    this.status = status;
    this.code = code;
  }
}

const SNAPSHOT_HEADER = 'X-Papyra-Snapshot';
const UNLOCK_HEADER = 'X-Unlock-Token';

async function refusal(res: Response): Promise<JournalError> {
  const data = (await res.clone().json().catch(() => null)) as { error?: string; code?: string } | null;
  return new JournalError(res.status, data?.code ?? null, data?.error ?? `The journal answered ${res.status}.`);
}

async function read<T>(res: Response): Promise<T> {
  if (!res.ok) throw await refusal(res);
  return (await res.json()) as T;
}

// ── Reads ─────────────────────────────────────────────────────────────────────

export async function fetchToday(): Promise<JournalToday> {
  const res = await fetch('/api/journal/today');
  setSync({ online: res.headers.get('X-Papyra-Cache') !== 'hit' });
  const today = await read<JournalToday>(res);
  return { ...today, entry: await withQueued(today.entry) };
}

export interface LoadedEntry {
  entry: JournalEntry;
  /** Names the body (its hash): what a save sends back as If-Match. */
  etag: string | null;
}

export async function fetchEntry(date: string, unlockToken?: string | null): Promise<LoadedEntry> {
  const res = await fetch(`/api/journal/${date}`, unlockToken ? { headers: { [UNLOCK_HEADER]: unlockToken } } : undefined);
  const entry = await read<JournalEntry>(res);
  const etag = res.headers.get('ETag');
  return { entry: await withQueued(entry), etag };
}

/** Lay an unsent offline edit over what the server has, so the page shows the person's own latest text. */
async function withQueued(entry: JournalEntry): Promise<JournalEntry> {
  const queued = await pendingJournalWrite(entry.date).catch(() => undefined);
  if (!queued || entry.future) return entry;
  const { body, mood, tags } = queued.patch;
  return {
    ...entry,
    exists: true,
    body: body ?? entry.body,
    mood: (mood === undefined ? entry.mood : mood) as JournalEntry['mood'],
    tags: tags ?? entry.tags,
  };
}

export async function fetchRange(from: string, to: string): Promise<JournalRange> {
  return read<JournalRange>(await fetch(`/api/journal?from=${from}&to=${to}`));
}

export async function fetchStats(): Promise<JournalStats> {
  return read<JournalStats>(await fetch('/api/journal/stats'));
}

export async function fetchOnThisDay(date: string): Promise<JournalSummary[]> {
  const data = await read<{ entries: JournalSummary[] }>(await fetch(`/api/journal/on-this-day?date=${date}`));
  return data.entries;
}

export async function fetchPrefs(): Promise<{ settings: JournalPrefs; pinSet: boolean }> {
  return read(await fetch('/api/journal/settings'));
}

export async function savePrefs(patch: JournalPrefsPatch): Promise<{ settings: JournalPrefs; pinSet: boolean }> {
  return read(await fetch('/api/journal/settings', {
    method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(patch),
  }));
}

// ── Writes ────────────────────────────────────────────────────────────────────

export type SaveResult =
  | { status: 'saved'; entry: JournalEntry; etag: string | null }
  /** Parked in the offline queue; it uploads when the server is reachable. */
  | { status: 'queued' }
  /** Another device wrote this day first. `body` is what it holds now. */
  | { status: 'stale'; body: string; etag: string | null };

export interface SaveOptions {
  /** The ETag the day was read with — the revision this edit is made against. */
  baseHash?: string | null;
  from?: string;
  /** Archive the revision this write replaces, even inside the history throttle. */
  forceSnapshot?: boolean;
  unlockToken?: string | null;
  /** The day is locked: its text is stored here only if it can't be sent. */
  locked?: boolean;
}

function hashOf(etag: string | null | undefined): string | undefined {
  return etag ? etag.replace(/^W\//, '').replace(/"/g, '') : undefined;
}

const turn = (date: string) => `day:${date}`;

const NOT_HERE = new Set(['journal_off', 'trashed']);

function putDay(
  date: string, patch: JournalPatch, baseHash: string | undefined, force: boolean, timeout: number, unlockToken?: string | null,
): Promise<Response> {
  const headers: Record<string, string> = { 'Content-Type': 'application/json' };
  if (baseHash && patch.body !== undefined) headers['If-Match'] = `"${baseHash}"`;
  if (force) headers[SNAPSHOT_HEADER] = 'force';
  if (unlockToken) headers[UNLOCK_HEADER] = unlockToken;
  return fetch(`/api/journal/${date}`, {
    method: 'PUT', headers, body: JSON.stringify(patch), signal: AbortSignal.timeout(timeout),
  });
}

async function sendEarlier(
  entry: JournalWriteEntry, timeout: number, keep?: string, unlockToken?: string | null,
): Promise<Response | undefined> {
  for (const { body, baseHash, rev } of entry.earlier ?? []) {
    let res = await putDay(entry.date, { body }, baseHash, true, timeout, unlockToken);
    if (res.status === 412) res = await putDay(entry.date, { body }, undefined, true, timeout, unlockToken);
    if (!res.ok) return res;
    if (rev !== keep) await settleJournalWrite(entry.date, rev);
  }
  return undefined;
}

/**
 * Save a day. 'saved' when the API took it; 'queued' when it waits here for
 * later (offline, unreachable, session lapsed); 'stale' when the server moved on
 * (the caller decides — the editor shows the newer text and keeps the draft).
 * Throws a JournalError for a real refusal (a future day, a Trash day, a PIN not set…);
 * the text stays on this device then too.
 */
export async function saveEntry(date: string, patch: JournalPatch, opts: SaveOptions = {}): Promise<SaveResult> {
  const { body, mood, tags } = patch;
  // Only text, mood and tags wait offline: locking and archiving need the vault.
  const text = { ...(body !== undefined ? { body } : {}), ...(mood !== undefined ? { mood } : {}), ...(tags ? { tags } : {}) };
  const storable = Object.keys(text).length > 0;
  const plain = Object.keys(patch).length === Object.keys(text).length;
  const force = !!opts.forceSnapshot;
  const locked = !!opts.locked || !!opts.unlockToken;
  const fresh: JournalWriteEntry = {
    date, patch: text, baseHash: hashOf(opts.baseHash), queuedAt: new Date().toISOString(), rev: uuid(),
    ...(locked ? { locked: true } : {}),
    ...(force ? { forceSnapshot: true } : {}),
    ...(opts.from !== undefined && body !== undefined ? { from: opts.from } : {}),
  };
  let stored = plain && !locked && await queueJournalWrite(fresh, force).then(() => true, () => false);

  const park = async (): Promise<SaveResult> => {
    if (!stored && storable) await queueJournalWrite(fresh, force);
    stored = true;
    await refreshPending();
    setSync({ online: false });
    return { status: 'queued' };
  };

  if (!navigator.onLine || !getSyncState().online) return park();

  return inTurn(turn(date), async (): Promise<SaveResult> => {
    const waiting = await pendingJournalWrite(date).catch(() => undefined);
    if (stored && !waiting) {
      const now = await fetchEntry(date);
      if (body !== undefined && !now.entry.locked && now.entry.body.trim() !== body.trim()) return { status: 'stale', body: now.entry.body, etag: now.etag };
      return { status: 'saved', entry: now.entry, etag: now.etag };
    }
    const sending = stored && waiting ? waiting : mergeJournalWrite(waiting, fresh, force);
    const refuse = async (status: number, reason: string | null) => {
      if (!stored && storable) await queueJournalWrite(fresh, force);
      await refuseJournalWrite(date, sending.rev, { status, reason, at: new Date().toISOString() });
      await refreshPending();
    };

    let res: Response;
    try {
      res = await sendEarlier(sending, SAVE_TIMEOUT_MS, waiting?.rev === sending.rev ? undefined : waiting?.rev, opts.unlockToken)
        ?? await putDay(date, { ...patch, ...sending.patch } as JournalPatch, sending.baseHash, !!sending.forceSnapshot, SAVE_TIMEOUT_MS, opts.unlockToken);
    } catch {
      return park();
    }

    if (res.status === 412) {
      const data = (await res.json().catch(() => null)) as { body?: string; etag?: string } | null;
      await refuse(412, null);
      return { status: 'stale', body: data?.body ?? '', etag: data?.etag ?? res.headers.get('ETag') };
    }
    if (!res.ok) {
      const err = await refusal(res);
      const verdict = await judge(res);
      const vaultClosed = res.status === 401 && err.code === 'locked';
      // A day that can't be written (future, in Trash, PIN not set, vault closed) is the
      // caller's to explain; a server that can't be reached, a lapsed session or a
      // hiccup is not a reason to lose the text.
      if (verdict.kind === 'refused' || res.status === 409 || res.status === 423 || vaultClosed) {
        if (err.code && NOT_HERE.has(err.code)) {
          if (!stored && storable) await queueJournalWrite(fresh, force);
          await refreshPending();
        } else await refuse(res.status, err.message);
        throw err;
      }
      if (verdict.kind === 'signedOut') setSync({ authRequired: true });
      return park();
    }

    const etag = res.headers.get('ETag');
    await settleJournalWrite(date, stored ? sending.rev : waiting?.rev, hashOf(etag)).catch(() => undefined);
    await refreshPending();
    if (!getSyncState().online) setSync({ online: true });
    if (body !== undefined && sending.patch.body !== body) return { status: 'stale', body: sending.patch.body ?? '', etag };
    return { status: 'saved', entry: (await res.json()) as JournalEntry, etag };
  });
}

/** The writer chose the other device's text: their own unsent words for that day go. */
export async function dropUnsentDay(date: string, body: string): Promise<void> {
  await dropJournalText(date, body).catch(() => undefined);
  await refreshPending();
}

/** Append text to a day (the same call an agent on a key makes). */
export async function appendToDay(date: string, text: string, heading?: string): Promise<JournalEntry> {
  return read<JournalEntry>(await fetch(`/api/journal/${date}/append`, {
    method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ text, heading }),
  }));
}

/**
 * Replay the journal queue, oldest first. A day another device wrote meanwhile
 * (412) is overwritten by the queued text — last write wins, but the server
 * archives the newer revision first, so nothing is lost — and reported. A day
 * the server refuses stays here, and never holds up the days behind it.
 */
export async function flushJournalOutbox(): Promise<{ synced: number; conflicts: string[] }> {
  const queued = (await pendingJournalWrites().catch(() => [])).filter((e) => !e.refused && !writtenElsewhere(e));
  const conflicts: string[] = [];
  let synced = 0;
  if (queued.length === 0) return { synced, conflicts };

  setSync({ syncing: true });
  const account = await currentAccount();
  if (account !== 'same') {
    setSync({
      syncing: false,
      ...(account === 'signedOut' ? { authRequired: true } : {}),
      ...(account === 'away' ? { online: false } : {}),
    });
    return { synced, conflicts };
  }

  for (const { date } of queued) {
    const outcome = await inTurn(turn(date), async (): Promise<Verdict['kind'] | 'skipped' | 'off'> => {
      const entry = await pendingJournalWrite(date);
      if (!entry || entry.refused) return 'skipped';
      try {
        let res = await sendEarlier(entry, REPLAY_TIMEOUT_MS)
          ?? await putDay(date, entry.patch as JournalPatch, entry.baseHash, !!entry.forceSnapshot, REPLAY_TIMEOUT_MS);
        if (res.status === 412) {
          res = await putDay(date, entry.patch as JournalPatch, undefined, true, REPLAY_TIMEOUT_MS);
          if (res.ok) conflicts.push(date);
        }
        // A journal switched off (maybe on another device) answers 404 to everything. That is not
        // "this day doesn't exist": keep the whole queue; it goes up when the journal is back on.
        if (res.status === 404 && (await refusal(res)).code === 'journal_off') return 'off';
        const verdict = await judge(res);
        if (verdict.kind === 'saved') await settleJournalWrite(date, entry.rev, hashOf(res.headers.get('ETag')));
        if (verdict.kind === 'refused') {
          await refuseJournalWrite(date, entry.rev, { status: verdict.status, reason: verdict.reason, at: new Date().toISOString() });
        }
        return verdict.kind;
      } catch {
        return 'away';
      }
    });
    if (outcome === 'saved') synced += 1;
    if (outcome === 'off' || outcome === 'away' || outcome === 'signedOut') {
      setSync({
        syncing: false,
        ...(outcome === 'signedOut' ? { authRequired: true } : {}),
        ...(outcome === 'away' ? { online: false } : {}),
      });
      await refreshPending();
      return { synced, conflicts };
    }
  }
  await refreshPending();
  setSync({ syncing: false, online: true });
  return { synced, conflicts };
}

/** Seal every day that isn't (Settings → Journal). Needs a vault PIN; the person's, never a key's. */
export async function lockAllEntries(): Promise<{ locked: number }> {
  return read(await fetch('/api/journal/lock-all', { method: 'POST' }));
}

// ── Days set aside, and the pages a day can start from ────────────────────────

export async function fetchBin(state: 'archived' | 'trashed' | 'locked'): Promise<JournalSummary[]> {
  const data = await read<{ entries: JournalSummary[] }>(await fetch(`/api/journal/bin?state=${state}`));
  return data.entries;
}

/** Bring a day back from the Archive or the Trash. */
export async function restoreDay(date: string, from: 'archived' | 'trashed'): Promise<void> {
  const res = from === 'trashed'
    ? await fetch(`/api/notes/journal-${date}/untrash`, { method: 'POST' })
    : await fetch(`/api/journal/${date}`, {
      method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ archived: false }),
    });
  if (!res.ok) throw await refusal(res);
}

export async function fetchTemplates(): Promise<{ templates: JournalTemplate[]; defaultTemplate: string | null }> {
  return read(await fetch('/api/journal/templates'));
}

export async function saveTemplate(name: string, body: string): Promise<JournalTemplate> {
  return read(await fetch(`/api/journal/templates/${encodeURIComponent(name)}`, {
    method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ body }),
  }));
}

export async function deleteTemplate(name: string): Promise<void> {
  const res = await fetch(`/api/journal/templates/${encodeURIComponent(name)}`, { method: 'DELETE' });
  if (!res.ok) throw await refusal(res);
}
