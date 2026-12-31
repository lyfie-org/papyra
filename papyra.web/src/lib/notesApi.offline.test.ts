// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { Note } from '../types/note';
import { memoryOutbox, notes as queue } from '../test/memoryOutbox';

vi.mock('./outbox', () => memoryOutbox);
vi.mock('./queueOwner', () => ({ queueOwner: () => '7' }));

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
    await putNote('n1', payload('one'), snapshot[0]);
    await putNote('n1', payload('two'), { ...snapshot[0], body: 'one', updated: '2026-02-02T00:00:00Z' });
    expect(queue.get('n1')?.base).toBe('2026-01-01T00:00:00Z');
    expect(queue.get('n1')?.payload.body).toBe('two');
  });

  it('keeps a new note without a base', async () => {
    await putNote('new', payload('one'), 'new');
    await putNote('new', payload('two'), { ...payload('one'), updated: '2026-02-02T00:00:00Z' });
    expect(queue.get('new')?.base).toBeUndefined();
  });
});

describe('reading the notes with no network and no cached reply', () => {
  beforeEach(() => vi.stubGlobal('fetch', async () => { throw new TypeError('offline'); }));

  it('lays the queued edit over the notes already on screen', async () => {
    await putNote('n1', payload('- [x] alpha'), snapshot[0]);
    const notes = await fetchNotesMerged(snapshot);
    expect(notes.map((n) => n.body)).toEqual(['- [x] alpha']);
  });

  it('does the same when a proxy answers for a server that is down', async () => {
    vi.stubGlobal('fetch', async () => new Response('', { status: 503 }));
    await putNote('n1', payload('- [x] alpha'), snapshot[0]);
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
