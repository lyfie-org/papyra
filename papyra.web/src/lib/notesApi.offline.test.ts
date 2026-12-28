// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { Note } from '../types/note';
import type { OutboxEntry } from './outbox';

const queue = new Map<string, OutboxEntry>();

vi.mock('./outbox', () => ({
  queueWrite: async (e: OutboxEntry) => { queue.set(e.id, e); },
  pendingWrite: async (id: string) => queue.get(id),
  pendingWrites: async () => [...queue.values()],
  removeWrite: async (id: string) => { queue.delete(id); },
}));
vi.mock('./syncStatus', () => ({
  refreshPending: async () => queue.size,
  setSync: () => {},
  getSyncState: () => ({ online: false, conflicts: [] }),
}));

const { putNote, fetchNotesMerged } = await import('./notesApi');

const payload = (body: string) => ({
  title: 'List', tags: [], color: null, pinned: false, archived: false, kind: 'todo' as const, body,
});
const snapshot: Note[] = [{
  id: 'n1', title: 'List', tags: [], color: null, pinned: false, archived: false,
  kind: 'todo', trashed: false, updated: '2026-01-01T00:00:00Z', body: '- [ ] alpha',
}];

beforeEach(() => queue.clear());
afterEach(() => vi.unstubAllGlobals());

describe('a second offline edit', () => {
  it('keeps the revision the first one started from', async () => {
    await putNote('n1', payload('one'), '2026-01-01T00:00:00Z');
    await putNote('n1', payload('two'), '2026-02-02T00:00:00Z');
    expect(queue.get('n1')?.base).toBe('2026-01-01T00:00:00Z');
    expect(queue.get('n1')?.payload.body).toBe('two');
  });

  it('keeps a new note without a base', async () => {
    await putNote('new', payload('one'), undefined);
    await putNote('new', payload('two'), '2026-02-02T00:00:00Z');
    expect(queue.get('new')?.base).toBeUndefined();
  });
});

describe('reading the notes with no network and no cached reply', () => {
  beforeEach(() => vi.stubGlobal('fetch', async () => { throw new TypeError('offline'); }));

  it('lays the queued edit over the notes already on screen', async () => {
    await putNote('n1', payload('- [x] alpha'), snapshot[0].updated);
    const notes = await fetchNotesMerged(snapshot);
    expect(notes.map((n) => n.body)).toEqual(['- [x] alpha']);
  });

  it('does the same when a proxy answers for a server that is down', async () => {
    vi.stubGlobal('fetch', async () => new Response('', { status: 503 }));
    await putNote('n1', payload('- [x] alpha'), snapshot[0].updated);
    expect((await fetchNotesMerged(snapshot)).map((n) => n.body)).toEqual(['- [x] alpha']);
  });

  it('still reports a refusal rather than showing old notes', async () => {
    vi.stubGlobal('fetch', async () => new Response('', { status: 401 }));
    await expect(fetchNotesMerged(snapshot)).rejects.toThrow('401');
  });

  it('still fails when there is nothing to show', async () => {
    await expect(fetchNotesMerged()).rejects.toThrow('offline');
  });
});
