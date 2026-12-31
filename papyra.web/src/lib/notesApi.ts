// The single seam every note write goes through. Online it is a plain PUT;
// offline (or when the API is simply unreachable) the write lands in the
// IndexedDB outbox instead of throwing, and the sync engine replays it when the
// connection returns. Reads merge the outbox back over the server snapshot so
// the UI always shows the user's own latest text, online or not.

import type { Note } from '../types/note';
import {
  attemptWrite, pendingWrite, pendingWrites, queueWrite, refuseWrite, settleWrite, writtenElsewhere,
  type NoteState, type NoteWritePayload, type OutboxEntry, type Refusal,
} from './outbox';
import { mergeNoteWrite, refuseNote, settleNote, stateOf } from './outboxMerge';
import { inTurn } from './inTurn';
import { queueOwner } from './queueOwner';
import { currentAccount, judge, REPLAY_TIMEOUT_MS, SAVE_TIMEOUT_MS, type Verdict } from './saveVerdict';
import { refreshPending, setSync, getSyncState, type MergeKind } from './syncStatus';
import { fetchWithProgress } from './progress';
import { uuid } from './uuid';

/** `refused`: the server would not take it, so it is kept here for the person to look at. */
export type SaveOutcome = 'saved' | 'queued' | 'refused';

/** A failed fetch (TypeError) or a gateway-class status means "can't reach the API". */
function isOffline(res?: Response): boolean {
  if (!navigator.onLine) return true;
  if (!res) return true;
  return res.status === 502 || res.status === 503 || res.status === 504;
}

/**
 * A live (collaborative) editor's write carries `X-Papyra-Collab`: the API then
 * keeps the body that is on disk — the room's, flushed by the collab engine —
 * and takes only the metadata. Without it a stale body would be refused
 * (409 `collab_active`) and park in the outbox forever.
 */
export const COLLAB_HEADER = 'X-Papyra-Collab';

/**
 * `X-Papyra-Snapshot: force` — this write replaces a revision its editor never
 * adopted (the "modified externally" banner, an offline edit replayed over a
 * newer one). The API archives that revision first, past its snapshot throttle.
 */
export const SNAPSHOT_HEADER = 'X-Papyra-Snapshot';

function writeHeaders(collab: boolean, forceSnapshot = false): Record<string, string> {
  const headers: Record<string, string> = collab
    ? { 'Content-Type': 'application/json', [COLLAB_HEADER]: 'frontmatter' }
    : { 'Content-Type': 'application/json' };
  if (forceSnapshot) headers[SNAPSHOT_HEADER] = 'force';
  return headers;
}

export type EditStart = (NoteState & { updated?: string; secure?: boolean; trashed?: boolean }) | 'new';

function withStart({ payload, from, created }: OutboxEntry): NoteWritePayload & { base?: NoteState } {
  const base = created ? stateOf(payload) : from;
  return base ? { ...payload, base } : payload;
}

async function put(entry: OutboxEntry, forceSnapshot: boolean, detailsOnly: boolean, signal: AbortSignal): Promise<Response> {
  return fetch(`/api/notes/${encodeURIComponent(entry.id)}`, {
    method: 'PUT',
    headers: writeHeaders(detailsOnly, forceSnapshot),
    body: JSON.stringify(withStart(entry)),
    signal,
  });
}

async function openLive(res: Response): Promise<boolean> {
  if (res.status !== 409) return false;
  const code = ((await res.clone().json().catch(() => null)) as { code?: string } | null)?.code;
  return code === 'collab_active';
}

interface Sent { verdict: Verdict; updated?: string; kept?: boolean; what?: MergeKind; note?: Note }

function whatHappened(entry: OutboxEntry, answer: { outcome?: string; trashed?: boolean }): MergeKind | undefined {
  if (entry.from && answer.trashed && !entry.trashed) return 'trashed';
  if (answer.outcome === 'merged' || answer.outcome === 'kept_both') return answer.outcome;
  return answer.outcome === 'restored' && !entry.created ? 'restored' : undefined;
}

async function send(entry: OutboxEntry, forceSnapshot: boolean, timeout: number): Promise<Sent> {
  try {
    let res = await put(entry, forceSnapshot, !!entry.collab, AbortSignal.timeout(timeout));
    let kept = false;
    if (entry.from && await openLive(res)) res = await put(entry, forceSnapshot, !!entry.collab, AbortSignal.timeout(timeout));
    if (!entry.collab && await openLive(res)) {
      const version = await keepDraftVersion(entry.id, { title: entry.payload.title, body: entry.payload.body })
        .catch(() => undefined);
      if (version === undefined) return { verdict: { kind: 'later' } };
      kept = version !== null;
      res = await put(entry, false, true, AbortSignal.timeout(timeout));
    }
    const verdict = await judge(res);
    if (verdict.kind !== 'saved') return { verdict };
    const answer = ((await res.json().catch(() => null)) ?? {}) as Partial<Note> & { outcome?: string };
    const { outcome: _outcome, ...note } = answer;
    void _outcome;
    return {
      verdict, updated: answer.updated, kept, what: whatHappened(entry, answer),
      ...(note.id && note.updated && typeof note.body === 'string' ? { note: note as Note } : {}),
    };
  } catch {
    return { verdict: { kind: 'away' } };
  }
}

function refusalOf({ status, reason }: Extract<Verdict, { kind: 'refused' }>): Refusal {
  return { status, reason, at: new Date().toISOString() };
}

const REREADS = 3;
interface Landed { note: Note; owner: string | null; turn: number }
const landed = new Map<string, Landed>();
let turn = 0;

const newer = (a: Note, b: Note) => Date.parse(a.updated) > Date.parse(b.updated);

function outdated(notes: Note[], since: number): boolean {
  const listed = new Map(notes.map((n) => [n.id, n]));
  return [...landed.values()].some(({ note, turn: at }) => {
    const shown = listed.get(note.id);
    return at > since && (!shown || newer(note, shown));
  });
}

function withLanded(notes: Note[]): Note[] {
  const owner = queueOwner();
  return notes.map((shown) => {
    const saved = landed.get(shown.id);
    if (!saved || saved.owner !== owner || !newer(saved.note, shown)) return shown;
    return saved.note.secure ? { ...shown, updated: saved.note.updated } : { ...shown, ...saved.note };
  });
}

async function finish(entry: OutboxEntry, sent: Sent): Promise<void> {
  const { verdict } = sent;
  if (verdict.kind === 'saved') {
    if (sent.note) {
      const note = sent.note.secure || entry.locked ? { ...sent.note, secure: true, body: '' } : sent.note;
      landed.set(entry.id, { note, owner: queueOwner(), turn: ++turn });
    }
    await settleWrite(entry.id, entry.rev, sent.updated).catch(() => undefined);
    if (sent.kept) setSync({ keptInHistory: { id: entry.id, title: entry.payload.title } });
    if (sent.what) {
      const { merges } = getSyncState();
      setSync({ merges: [...merges, { id: entry.id, title: entry.payload.title, what: sent.what }] });
    }
  } else if (verdict.kind === 'refused') {
    await refuseWrite(entry.id, entry.rev, refusalOf(verdict));
  }
}

async function sendInOrder(
  first: OutboxEntry, stored: boolean, force: (entry: OutboxEntry) => boolean, timeout: number,
): Promise<{ entry: OutboxEntry; sent: Sent }> {
  let entry = first;
  for (;;) {
    const step = entry.earlier?.[0];
    if (!step) {
      const now = stored ? await attemptWrite(entry.id).catch(() => undefined) : undefined;
      if (now?.earlier?.length) { entry = now; continue; }
      entry = now ?? entry;
      const sent = await send(entry, force(entry), timeout);
      await finish(entry, sent);
      return { entry, sent };
    }
    const one: OutboxEntry = {
      id: entry.id, queuedAt: entry.queuedAt, base: entry.base, forceSnapshot: entry.forceSnapshot, ...step,
    };
    const sent = await send(one, force(one), timeout);
    const { verdict } = sent;
    const refused = verdict.kind === 'refused' ? refusalOf(verdict) : undefined;
    await finish(one, sent);
    if (verdict.kind !== 'saved' && !(refused && !step.aside)) return { entry: one, sent };
    const next = refused ? refuseNote(entry, step.rev, refused) : settleNote(entry, step.rev, sent.updated);
    const after = next ?? { ...entry, earlier: undefined };
    const waiting = stored ? await pendingWrite(entry.id).catch(() => undefined) : undefined;
    entry = waiting && waiting.earlier?.[0]?.rev !== step.rev ? waiting : after;
  }
}

/**
 * Persist a note. The edit is on this device before the request leaves, and
 * goes from here only once the server has that exact edit. Throws only when it
 * could be neither sent nor stored.
 */
export async function putNote(
  id: string,
  payload: NoteWritePayload,
  start?: EditStart,
  /**
   * `collab`: sent from a live editor — metadata only, the room owns the body.
   * `forceSnapshot`: replacing a revision the editor never adopted (see SNAPSHOT_HEADER).
   * `locked`: a locked note's text, which is stored here only if it can't be sent.
   */
  opts?: { collab?: boolean; forceSnapshot?: boolean; locked?: boolean },
): Promise<SaveOutcome> {
  const known = start && start !== 'new' ? start : undefined;
  const locked = !!opts?.locked || !!known?.secure;
  const entry: OutboxEntry = {
    id, payload, base: known?.updated, queuedAt: new Date().toISOString(), rev: uuid(),
    ...(known && !locked ? { from: stateOf(known) } : {}),
    ...(start === 'new' ? { created: true } : {}),
    ...(known?.trashed ? { trashed: true } : {}),
    ...(known?.secure && !opts?.locked && payload.body === '' ? { withheld: true } : {}),
    ...(opts?.collab ? { collab: true } : {}),
    ...(opts?.forceSnapshot ? { forceSnapshot: true } : {}),
    ...(opts?.locked ? { locked: true } : {}),
  };
  let stored = !entry.locked && await queueWrite(entry).then(() => true, () => false);

  const store = async () => {
    if (stored) return;
    await queueWrite(entry);
    stored = true;
  };

  // Don't make the user watch "Saving…" spin against a server we already know is
  // down — a refused connection can take seconds to fail. The hub tells us the
  // moment the API dies, so park straight away and let the engine replay.
  if (!navigator.onLine || !getSyncState().online) {
    await store();
    await refreshPending();
    setSync({ online: false });
    return 'queued';
  }

  return inTurn(id, async () => {
    const waiting = await pendingWrite(id).catch(() => undefined);
    if (stored && !waiting) return 'saved';
    const { entry: sending, sent } = stored && waiting
      ? await sendInOrder(waiting, true, (e) => !!e.forceSnapshot, SAVE_TIMEOUT_MS)
      : await sendUnstored(mergeNoteWrite(waiting, entry), waiting?.rev);

    if (sent.verdict.kind === 'saved') {
      await refreshPending();
      if (!getSyncState().online) setSync({ online: true });
      return 'saved';
    }
    if (!stored) {
      await store();
      await finish(sending, sent);
    }
    await refreshPending();
    if (sent.verdict.kind === 'refused') return 'refused';
    if (sent.verdict.kind === 'signedOut') setSync({ authRequired: true });
    setSync({ online: false });
    return 'queued';
  });
}

/**
 * Keep an editor's unsaved draft in the note's History without writing it to
 * the note (the "modified externally" banner's Review, which then adopts the
 * outside revision in its place). Returns the version that holds it, or null
 * when the draft reads the same as the note. Never parked in the outbox and
 * throws on any failure: the caller must not discard the draft unless it is kept.
 */
export async function keepDraftVersion(id: string, draft: { title: string; body: string }): Promise<string | null> {
  const res = await fetch(`/api/notes/${encodeURIComponent(id)}/snapshots`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(draft),
    signal: AbortSignal.timeout(SAVE_TIMEOUT_MS),
  });
  if (!res.ok) throw new Error(`POST /api/notes/${id}/snapshots failed: ${res.status}`);
  return ((await res.json()) as { id: string | null }).id;
}

async function sendUnstored(entry: OutboxEntry, waitingRev: string | undefined): Promise<{ entry: OutboxEntry; sent: Sent }> {
  if (entry.earlier?.length) return sendInOrder(entry, false, (e) => !!e.forceSnapshot, SAVE_TIMEOUT_MS);
  const sent = await send(entry, !!entry.forceSnapshot, SAVE_TIMEOUT_MS);
  if (sent.verdict.kind === 'saved') await finish({ ...entry, rev: waitingRev }, sent);
  return { entry, sent };
}

const editsIn = (entry: OutboxEntry) => [entry.rev, ...(entry.earlier ?? []).map((step) => step.rev)];

function leftElsewhere(before: OutboxEntry[], now: OutboxEntry[], since: number): boolean {
  const waiting = new Set(now.flatMap(editsIn));
  return before.some((entry) => !((landed.get(entry.id)?.turn ?? 0) > since) && editsIn(entry).some((rev) => !waiting.has(rev)));
}

/** Server snapshot with queued local edits laid over the top. */
export async function fetchNotesMerged(previous?: Note[]): Promise<Note[]> {
  let before = await pendingWrites().catch(() => []);
  for (let read = 1; ; read++) {
    const since = turn;
    const { notes, live } = await readNotes(previous);
    const queued = await pendingWrites().catch(() => []);
    if (live && read < REREADS && (outdated(notes, since) || leftElsewhere(before, queued, since))) {
      before = queued;
      continue;
    }
    const shown = mergeQueued(withLanded(notes), queued);
    if (live) for (const [id, { turn: at }] of landed) if (at <= since) landed.delete(id);
    return shown;
  }
}

async function readNotes(previous?: Note[]): Promise<{ notes: Note[]; live: boolean }> {
  let notes: Note[];
  let live = false;
  let res: Response | undefined;
  try {
    res = await fetchWithProgress('/api/notes');
    if (!res.ok) throw new Error(`GET /api/notes failed: ${res.status}`);
    notes = await res.json();
    // The service worker tags a cached replay, so a 200 that never touched the
    // network doesn't get mistaken for a healthy connection.
    live = res.headers.get('X-Papyra-Cache') !== 'hit';
    setSync({ online: live });
  } catch (err) {
    // Offline: the service worker replays the last good /api/notes response, so
    // this only really fails on a cold first-ever load with no cache.
    setSync({ online: false });
    if (!previous || !isOffline(res)) throw err;
    notes = previous;
  }
  return { notes, live };
}

/**
 * Lay queued (unsynced) writes over the server snapshot. A note the user edited
 * offline shows their text, and a note they created offline appears at all —
 * both stamped with the queue time so recency sorting puts them where the user
 * expects. Pure, so it's unit-testable without IndexedDB.
 */
export function mergeQueued(notes: Note[], queued: OutboxEntry[]): Note[] {
  if (queued.length === 0) return notes;
  const byId = new Map(notes.map((n) => [n.id, n]));
  for (const entry of queued) {
    const existing = byId.get(entry.id);
    // A live editor's queued write is metadata only; its body is a placeholder
    // the server will ignore, so it must not paint over the room's text either.
    if (entry.collab && existing) {
      const { body: _ignored, ...meta } = entry.payload;
      void _ignored;
      byId.set(entry.id, { ...existing, ...meta, id: entry.id, updated: entry.queuedAt });
      continue;
    }
    byId.set(entry.id, {
      ...(existing ?? {
        id: entry.id, trashed: false, secure: false, updated: entry.queuedAt,
      } as Note),
      ...entry.payload,
      id: entry.id,
      updated: entry.queuedAt,
    });
  }
  return [...byId.values()];
}

/**
 * Replay the outbox oldest-first. Last-write-wins: a queued edit overwrites a
 * newer server revision, but that revision is archived first — the write asks
 * for it (SNAPSHOT_HEADER) past the API's snapshot throttle, which would
 * otherwise fold it away — so the overwritten text stays recoverable, and we
 * surface which notes that happened to. An edit the server refuses stays, and
 * never holds up the ones behind it.
 */
export async function flushOutbox(): Promise<{ synced: number; conflicts: string[] }> {
  const conflicts: string[] = [];
  let synced = 0;
  const queued = (await pendingWrites().catch(() => [])).filter((e) => !e.refused && !writtenElsewhere(e));
  if (queued.length === 0) {
    await refreshPending();
    return { synced, conflicts };
  }

  const stop = async (kind: Verdict['kind']) => {
    setSync(kind === 'signedOut' ? { syncing: false, authRequired: true } : { syncing: false, online: false });
    await refreshPending();
    return { synced, conflicts };
  };

  setSync({ syncing: true });
  const account = await currentAccount();
  if (account === 'other') {
    setSync({ syncing: false });
    return { synced, conflicts };
  }
  if (account !== 'same') return stop(account);

  // One snapshot of the server state is enough to spot revisions that moved on
  // while we were away.
  let serverById = new Map<string, Note>();
  if (queued.some((e) => !e.from && !e.created)) try {
    const res = await fetch('/api/notes');
    const verdict = await judge(res);
    if (verdict.kind !== 'saved') return await stop(verdict.kind);
    serverById = new Map(((await res.json()) as Note[]).map((n) => [n.id, n]));
  } catch {
    return stop('away');
  }

  for (const { id } of queued) {
    const outcome = await inTurn(id, async (): Promise<Verdict['kind'] | 'skipped'> => {
      const entry = await pendingWrite(id);
      if (!entry || entry.refused) return 'skipped';
      const server = serverById.get(id);
      const movedOn = !!(server && !entry.from && entry.base && server.updated > entry.base);
      const { sent } = await sendInOrder(entry, true, (e) => !!e.forceSnapshot || (e.from ? !e.collab : movedOn), REPLAY_TIMEOUT_MS);
      if (sent.verdict.kind === 'saved' && (movedOn || sent.kept)) conflicts.push(entry.payload.title || id);
      return sent.verdict.kind;
    });
    if (outcome === 'saved') synced += 1;
    if (outcome === 'away' || outcome === 'signedOut') return stop(outcome);
  }

  const pending = await refreshPending();
  setSync({
    syncing: false,
    online: true,
    authRequired: false,
    lastSyncedAt: pending === 0 ? new Date().toISOString() : getSyncState().lastSyncedAt,
    conflicts: conflicts.length ? conflicts : getSyncState().conflicts,
  });
  return { synced, conflicts };
}

export type { NoteWritePayload, OutboxEntry };
