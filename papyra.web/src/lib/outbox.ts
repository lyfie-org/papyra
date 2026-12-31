import { queueOwner } from './queueOwner';
import { attemptNote, dropDay, mergeJournalWrite, mergeNoteWrite, refuseNote, settleDay, settleNote } from './outboxMerge';
import { uuid } from './uuid';

export interface NoteWritePayload {
  title: string;
  tags: string[];
  color: string | null;
  pinned: boolean;
  archived: boolean;
  kind: 'note' | 'todo' | 'inbox';
  body: string;
  /** Omitted leaves the note's lock state alone, matching the API. */
  secure?: boolean;
}

export type NoteState = Omit<NoteWritePayload, 'secure'>;

/** Why the server would not take a write. It waits here for the person to decide. */
export interface Refusal {
  status: number;
  /** The server's own words, when it gave any. */
  reason: string | null;
  at: string;
}

interface Queued {
  /** When the edit was queued (ISO), surfaced in the UI. */
  queuedAt: string;
  /** Names this exact edit: only the edit that was sent is ever removed. */
  rev?: string;
  owner?: string;
  tab?: string;
  /** Text of a locked note or day: shown and copied only while the vault is open. */
  locked?: boolean;
  refused?: Refusal;
}

export interface NoteStep {
  payload: NoteWritePayload;
  from?: NoteState;
  created?: boolean;
  collab?: boolean;
  trashed?: boolean;
  aside?: boolean;
  rev?: string;
}

export interface OutboxEntry extends Queued, NoteStep {
  id: string;
  attempted?: boolean;
  earlier?: NoteStep[];
  withheld?: boolean;
  /** `updated` of the server revision this edit was based on (ISO), if known. */
  base?: string;
  /**
   * Written from a live (collaborative) editor: only the metadata is the
   * writer's — the body belongs to the room, so the server keeps its own.
   */
  collab?: boolean;
  /**
   * The write replaces a revision its editor never adopted: the replay asks
   * the API to archive that revision first (see notesApi SNAPSHOT_HEADER).
   */
  forceSnapshot?: boolean;
}

export interface JournalStep {
  body: string;
  baseHash?: string;
  rev?: string;
}

export interface JournalWriteEntry extends Queued {
  date: string;
  /** Absent fields keep what the server has. */
  patch: { body?: string; mood?: number | null; tags?: string[] };
  /** The ETag (body hash) this edit was made against, if the day existed. */
  baseHash?: string;
  forceSnapshot?: boolean;
  from?: string;
  earlier?: JournalStep[];
}

export interface WriteCounts { waiting: number; refused: number }

const DB_NAME = 'papyra-unsent';
const LEGACY_DB = 'papyra-outbox';
const NOTES = 'notes';
const DAYS = 'days';
type StoreName = typeof NOTES | typeof DAYS;
type Row<T> = T & { key: string; owner: string };

const TAB = uuid();
const FRESH_MS = 10_000;

let dbPromise: Promise<IDBDatabase> | null = null;

function openDb(name: string, upgrade?: (db: IDBDatabase) => void): Promise<IDBDatabase> {
  return new Promise((resolve, reject) => {
    const req = upgrade ? indexedDB.open(name, 1) : indexedDB.open(name);
    req.onupgradeneeded = () => upgrade?.(req.result);
    req.onsuccess = () => resolve(req.result);
    req.onerror = () => reject(req.error);
  });
}

function done(tx: IDBTransaction): Promise<void> {
  return new Promise((resolve, reject) => {
    tx.oncomplete = () => resolve();
    tx.onabort = () => reject(tx.error);
    tx.onerror = () => reject(tx.error);
  });
}

function all<T>(store: IDBObjectStore): Promise<T[]> {
  return new Promise((resolve, reject) => {
    const req = store.getAll() as IDBRequest<T[]>;
    req.onsuccess = () => resolve(req.result);
    req.onerror = () => reject(req.error);
  });
}

async function connect(): Promise<IDBDatabase> {
  dbPromise ??= openDb(DB_NAME, (db) => {
    for (const name of [NOTES, DAYS]) {
      if (!db.objectStoreNames.contains(name)) db.createObjectStore(name, { keyPath: 'key' });
    }
  }).then((db) => {
    db.onversionchange = () => { db.close(); dbPromise = null; };
    return db;
  }).catch((err: unknown) => { dbPromise = null; throw err; });
  return dbPromise;
}

let carriedOver: Promise<void> | null = null;

async function carryOver(owner: string): Promise<void> {
  const old = await openDb(LEGACY_DB);
  try {
    const stores = [['writes', NOTES, 'id'], ['journal-writes', DAYS, 'date']] as const;
    for (const [from, to, idField] of stores) {
      if (!old.objectStoreNames.contains(from)) continue;
      const rows = await all<Record<string, unknown>>(old.transaction(from, 'readonly').objectStore(from));
      if (rows.length === 0) continue;
      const db = await connect();
      const put = db.transaction(to, 'readwrite');
      for (const row of rows) {
        const key = `${owner}|${String(row[idField])}`;
        const store = put.objectStore(to);
        const have = store.getKey(key);
        have.onsuccess = () => {
          if (have.result === undefined) store.put({ ...row, key, owner, rev: uuid() });
        };
      }
      await done(put);
      const clear = old.transaction(from, 'readwrite');
      for (const row of rows) clear.objectStore(from).delete(row[idField] as string);
      await done(clear);
    }
  } finally {
    old.close();
  }
}

function requireOwner(): string {
  const owner = queueOwner();
  if (!owner) throw new Error('Nobody is signed in.');
  return owner;
}

async function ready(owner: string): Promise<IDBDatabase> {
  carriedOver ??= carryOver(owner).catch(() => { carriedOver = null; });
  await carriedOver;
  return connect();
}

async function change<T extends Queued>(
  name: StoreName, id: string, next: (now: Row<T> | undefined) => T | null | undefined,
): Promise<T | undefined> {
  const owner = requireOwner();
  const db = await ready(owner);
  const key = `${owner}|${id}`;
  const tx = db.transaction(name, 'readwrite');
  const store = tx.objectStore(name);
  let result: T | undefined;
  const req = store.get(key) as IDBRequest<Row<T> | undefined>;
  req.onsuccess = () => {
    const now = req.result;
    const value = next(now);
    if (value === undefined) { result = now; return; }
    if (value === null) { store.delete(key); return; }
    result = value;
    store.put({ ...value, key, owner });
  };
  await done(tx);
  return result;
}

async function readAll<T extends Queued>(name: StoreName): Promise<T[]> {
  const owner = queueOwner();
  if (!owner) return [];
  const db = await ready(owner);
  const rows = await all<Row<T>>(db.transaction(name, 'readonly').objectStore(name));
  return rows.filter((r) => r.owner === owner).sort((a, b) => a.queuedAt.localeCompare(b.queuedAt));
}

const refuse = <T extends Queued>(rev: string | undefined, refused: Refusal) =>
  (now: T | undefined): T | undefined => (now && now.rev === rev ? { ...now, refused } : undefined);

const retry = <T extends Queued>(now: T | undefined): T | undefined =>
  (now ? { ...now, refused: undefined } : undefined);

/** Queue a note's edit, folding in whatever of it was already waiting. */
export async function queueWrite(entry: OutboxEntry): Promise<OutboxEntry> {
  const stored = await change<OutboxEntry>(NOTES, entry.id, (now) => mergeNoteWrite(now, { ...entry, tab: TAB }));
  return stored ?? entry;
}

/** This account's queued writes, oldest first. */
export function pendingWrites(): Promise<OutboxEntry[]> {
  return readAll<OutboxEntry>(NOTES);
}

export async function pendingWrite(id: string): Promise<OutboxEntry | undefined> {
  return (await pendingWrites()).find((e) => e.id === id);
}

/** The server has `rev`. A newer edit that arrived meanwhile stays, now based on what was just saved. */
export async function settleWrite(id: string, rev: string | undefined, updated?: string): Promise<void> {
  await change<OutboxEntry>(NOTES, id, (now) => settleNote(now, rev, updated));
}

export async function refuseWrite(id: string, rev: string | undefined, refused: Refusal): Promise<void> {
  await change<OutboxEntry>(NOTES, id, (now) => refuseNote(now, rev, refused));
}

export function attemptWrite(id: string): Promise<OutboxEntry | undefined> {
  return change<OutboxEntry>(NOTES, id, attemptNote);
}

export async function retryWrite(id: string): Promise<void> {
  await change<OutboxEntry>(NOTES, id, retry<OutboxEntry>);
}

/** Throw a queued edit away. Only ever because the person said so. */
export async function removeWrite(id: string): Promise<void> {
  await change<OutboxEntry>(NOTES, id, () => null);
}

export async function queueJournalWrite(entry: JournalWriteEntry, rebase = false): Promise<JournalWriteEntry> {
  const stored = await change<JournalWriteEntry>(DAYS, entry.date, (now) => mergeJournalWrite(now, { ...entry, tab: TAB }, rebase));
  return stored ?? entry;
}

export function pendingJournalWrites(): Promise<JournalWriteEntry[]> {
  return readAll<JournalWriteEntry>(DAYS);
}

export async function pendingJournalWrite(date: string): Promise<JournalWriteEntry | undefined> {
  return (await pendingJournalWrites()).find((e) => e.date === date);
}

export async function settleJournalWrite(date: string, rev: string | undefined, baseHash?: string): Promise<void> {
  await change<JournalWriteEntry>(DAYS, date, (now) => settleDay(now, rev, baseHash));
}

export async function refuseJournalWrite(date: string, rev: string | undefined, refused: Refusal): Promise<void> {
  await change<JournalWriteEntry>(DAYS, date, refuse<JournalWriteEntry>(rev, refused));
}

export async function retryJournalWrite(date: string): Promise<void> {
  await change<JournalWriteEntry>(DAYS, date, retry<JournalWriteEntry>);
}

export async function dropJournalText(date: string, body: string): Promise<void> {
  await change<JournalWriteEntry>(DAYS, date, (now) => dropDay(now, body));
}

export async function removeJournalWrite(date: string): Promise<void> {
  await change<JournalWriteEntry>(DAYS, date, () => null);
}

export async function countWrites(): Promise<WriteCounts> {
  try {
    const rows: Queued[] = [...await pendingWrites(), ...await pendingJournalWrites()];
    const refused = rows.filter((r) => r.refused).length;
    return { waiting: rows.length - refused, refused };
  } catch {
    return { waiting: 0, refused: 0 };
  }
}

/** Another tab queued this moments ago and is most likely sending it itself. */
export function writtenElsewhere(entry: { tab?: string; queuedAt: string }): boolean {
  return !!entry.tab && entry.tab !== TAB && Date.now() - Date.parse(entry.queuedAt) < FRESH_MS;
}

/** Drop this account's unsent edits: the person chose to, when signing out. */
export async function clearWrites(): Promise<void> {
  for (const entry of await pendingWrites()) await removeWrite(entry.id);
  for (const entry of await pendingJournalWrites()) await removeJournalWrite(entry.date);
}
