// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { Note } from '../types/note';
import { memoryOutbox, notes } from '../test/memoryOutbox';

vi.mock('./outbox', () => memoryOutbox);
vi.mock('./queueOwner', () => ({ queueOwner: () => '7' }));

const { putNote, flushOutbox, fetchNotesMerged } = await import('./notesApi');
const { getSyncState, setSync } = await import('./syncStatus');

const note = (body: string, over: Partial<Note> = {}): Note => ({
  id: 'n', title: 'T', tags: [], color: null, pinned: false, archived: false, kind: 'note',
  trashed: false, secure: false, updated: '2026-01-01T00:00:00Z', body, ...over,
});
const payload = (body: string, over = {}) => ({
  title: 'T', tags: [], color: null, pinned: false, archived: false, kind: 'note' as const, body, ...over,
});
interface Sent { body: string; pinned: boolean; base?: { body: string; pinned: boolean } }
type Answer = (sent: Sent, n: number) => Response | Promise<Response>;

const json = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
const lost = () => { throw new TypeError('connection lost'); };
let sent: Sent[];

function server(answer: Answer) {
  vi.stubGlobal('fetch', async (url: string, init?: RequestInit) => {
    if (url === '/api/auth/me') return json({ id: 7 });
    if (url === '/api/notes') return json([]);
    if (url.endsWith('/snapshots')) return json({ id: 'v' });
    const body = JSON.parse(String(init?.body)) as Sent;
    sent.push(body);
    return answer(body, sent.length);
  });
}
const steps = () => sent.map((s) => [s.base?.body, s.body]);
const offline = () => setSync({ online: false });
const online = () => setSync({ online: true });

beforeEach(() => {
  notes.clear();
  sent = [];
  setSync({ online: true, pending: 0, attention: 0, authRequired: false, syncing: false, merges: [] });
});
afterEach(() => vi.unstubAllGlobals());

describe('what an edit started from', () => {
  it('goes up with it', async () => {
    server(() => json({}));
    await putNote('n', payload('b'), note('a'));
    expect(sent[0].base).toEqual({ title: 'T', tags: [], color: null, pinned: false, archived: false, kind: 'note', body: 'a' });
  });

  it('stays the first one while edits wait', async () => {
    offline();
    await putNote('n', payload('b'), note('a'));
    await putNote('n', payload('c'), note('b'));
    online();
    server(() => json({}));
    await flushOutbox();
    expect(steps()).toEqual([['a', 'c']]);
    expect(notes.size).toBe(0);
  });

  it('is never sent or stored for a locked note', async () => {
    server(() => json({}));
    await putNote('n', payload('secret 2'), note('secret 1', { secure: true }), { locked: true });
    expect(sent[0].base).toBeUndefined();
    offline();
    await putNote('n', payload('secret 3'), note('secret 2', { secure: true }), { locked: true });
    expect(JSON.stringify([...notes.values()])).not.toContain('secret 2');
  });

  it('is the version the person chose to replace, sent after what was waiting', async () => {
    offline();
    await putNote('n', payload('b'), note('a'));
    await putNote('n', payload('b and mine'), note('theirs'), { forceSnapshot: true });
    online();
    server(() => json({}));
    await flushOutbox();
    expect(steps()).toEqual([['a', 'b'], ['theirs', 'b and mine']]);
  });

  it('is the note itself for a new one, so sending it twice is harmless', async () => {
    server(() => json({ outcome: 'restored' }));
    await putNote('n', payload('hello'), 'new');
    expect(steps()).toEqual([['hello', 'hello']]);
    expect(getSyncState().merges).toEqual([]);
  });
});

describe('an upload that got no answer', () => {
  it('is sent again as it was before anything newer', async () => {
    server((_s, n) => (n === 1 ? lost() : json({})));
    await putNote('n', payload('b'), note('a'));
    await putNote('n', payload('c'), note('b'));
    await flushOutbox();
    expect(steps().slice(0, 3)).toEqual([['a', 'b'], ['a', 'b'], ['b', 'c']]);
    expect(notes.size).toBe(0);
  });

  it('folds everything typed after it into one edit', async () => {
    server(() => lost());
    await putNote('n', payload('b'), note('a'));
    offline();
    await putNote('n', payload('c'), note('b'));
    await putNote('n', payload('d'), note('c'));
    online();
    sent = [];
    server(() => json({}));
    await flushOutbox();
    expect(steps()).toEqual([['a', 'b'], ['b', 'd']]);
  });

  it('is not sent twice when the newer edit was typed while it was in the air', async () => {
    server(async (s) => {
      if (s.body === 'b') { offline(); await putNote('n', payload('c'), note('b')); online(); }
      return json({});
    });
    await putNote('n', payload('b'), note('a'));
    await flushOutbox();
    expect(steps()).toEqual([['a', 'b'], ['b', 'c']]);
    expect(notes.size).toBe(0);
  });

  it('is folded into the newer edit once the server refuses it', async () => {
    server(() => lost());
    await putNote('n', payload('far too big'), note('a'));
    offline();
    await putNote('n', payload('small'), note('far too big'));
    online();
    sent = [];
    server((s) => (s.body === 'far too big' ? json({ error: 'Too big.' }, 413) : json({})));
    await flushOutbox();
    expect(steps()).toEqual([['a', 'far too big'], ['a', 'small']]);
    expect(notes.size).toBe(0);
  });
});

describe('two edits that do not build on each other', () => {
  it('both go up, each with its own start', async () => {
    offline();
    await putNote('n', payload('a + first tab'), note('a'));
    await putNote('n', payload('a + second tab'), note('a'));
    online();
    server(() => json({}));
    await flushOutbox();
    expect(steps()).toEqual([['a', 'a + first tab'], ['a', 'a + second tab']]);
  });

  it('a pin from a stale card never takes the waiting text back', async () => {
    offline();
    await putNote('n', payload('typed'), note('a'));
    await putNote('n', payload('a', { pinned: true }), note('a'));
    online();
    server(() => json({}));
    await flushOutbox();
    expect(sent.map((s) => [s.base?.body, s.body, s.base?.pinned, s.pinned]))
      .toEqual([['a', 'typed', false, false], ['a', 'a', false, true]]);
  });
});

describe('an edit sent later', () => {
  it('asks for the version it replaces to be kept, for servers that can’t merge', async () => {
    const asked: (string | null)[] = [];
    offline();
    await putNote('n', payload('b'), note('a'));
    online();
    vi.stubGlobal('fetch', async (url: string, init?: RequestInit) => {
      if (url === '/api/auth/me') return json({ id: 7 });
      asked.push(new Headers(init?.headers).get('X-Papyra-Snapshot'));
      return json({});
    });
    await flushOutbox();
    expect(asked).toEqual(['force']);
  });
});

describe('reading the notes while a save lands', () => {
  const slowList = (landing: () => Promise<unknown>, before: Note[], after: Note[]) => {
    let reads = 0;
    vi.stubGlobal('fetch', async (url: string, init?: RequestInit) => {
      if (url === '/api/auth/me') return json({ id: 7 });
      if (url === '/api/notes') {
        reads += 1;
        if (reads > 1) return json(after);
        await landing();
        return json(before);
      }
      sent.push(JSON.parse(String(init?.body)) as Sent);
      return json({ ...note('b'), updated: '2026-01-01T00:00:05Z', outcome: 'saved' });
    });
    return () => reads;
  };

  it('never shows the text from before a save made here', async () => {
    slowList(() => putNote('n', payload('b'), note('a')), [note('a')], [note('b')]);
    expect((await fetchNotesMerged()).map((n) => n.body)).toEqual(['b']);
  });

  it('reads again when another tab’s edit landed meanwhile', async () => {
    notes.set('n', { id: 'n', payload: payload('b'), from: payload('a'), queuedAt: '1', rev: 'r' });
    const reads = slowList(async () => { notes.delete('n'); }, [note('a')], [note('b')]);
    expect((await fetchNotesMerged()).map((n) => n.body)).toEqual(['b']);
    expect(reads()).toBe(2);
  });

  const saves = (list: () => Response) => vi.stubGlobal('fetch', async (url: string, init?: RequestInit) => {
    if (url === '/api/auth/me') return json({ id: 7 });
    if (url === '/api/notes') return list();
    sent.push(JSON.parse(String(init?.body)) as Sent);
    return json({ ...note('b, merged'), updated: '2026-01-01T00:00:05Z', outcome: 'merged' });
  });

  it('still shows what was saved when the list can’t be read afterwards', async () => {
    saves(lost);
    await putNote('n', payload('b'), note('a'));
    const shown = await fetchNotesMerged([note('a')]);
    expect(shown).toEqual([note('b, merged', { updated: '2026-01-01T00:00:05Z' })]);
  });

  it('still shows it over an older copy kept for offline use', async () => {
    saves(() => new Response(JSON.stringify([note('a')]), { headers: { 'X-Papyra-Cache': 'hit' } }));
    await putNote('n', payload('b'), note('a'));
    expect((await fetchNotesMerged()).map((n) => n.body)).toEqual(['b, merged']);
  });

  it('believes the server again once it answers', async () => {
    let list: () => Response = () => json([]);
    saves(() => list());
    await putNote('n', payload('b'), note('a'));
    expect(await fetchNotesMerged([note('a')])).toEqual([]);
    list = lost;
    expect((await fetchNotesMerged([note('a')])).map((n) => n.body)).toEqual(['a']);
  });

  it('never keeps a locked note’s text', async () => {
    vi.stubGlobal('fetch', async (url: string) => (url === '/api/notes' ? lost() : json(note('secret', { secure: true, updated: '2026-01-01T00:00:05Z' }))));
    await putNote('n', payload('secret'), note('', { secure: true }), { locked: true });
    expect((await fetchNotesMerged([note('', { secure: true })])).map((n) => n.body)).toEqual(['']);
  });

  it('keeps a newer version the list already has', async () => {
    slowList(() => putNote('n', payload('b'), note('a')), [note('newer', { updated: '2026-01-01T00:00:09Z' })], []);
    expect((await fetchNotesMerged()).map((n) => n.body)).toEqual(['newer']);
  });
});

describe('the server’s answer', () => {
  it.each(['merged', 'kept_both', 'restored'] as const)('says when an edit was %s', async (outcome) => {
    server(() => json({ outcome }));
    await putNote('n', payload('b'), note('a'));
    expect(getSyncState().merges).toEqual([{ id: 'n', title: 'T', what: outcome }]);
  });

  it('says when the note had gone to Trash meanwhile, but not when it was there already', async () => {
    server(() => json({ outcome: 'saved', trashed: true }));
    await putNote('n', payload('b'), note('a'));
    expect(getSyncState().merges).toEqual([{ id: 'n', title: 'T', what: 'trashed' }]);
    setSync({ merges: [] });
    await putNote('n', payload('c'), note('b', { trashed: true }));
    expect(getSyncState().merges).toEqual([]);
  });

  it('stays quiet about a plain save', async () => {
    server(() => json({ outcome: 'saved', trashed: false }));
    await putNote('n', payload('b'), note('a'));
    expect(getSyncState().merges).toEqual([]);
  });

  it('a room that opened mid-save gets the same edit once more', async () => {
    server((_s, n) => (n === 1 ? json({ code: 'collab_active' }, 409) : json({ outcome: 'merged' })));
    expect(await putNote('n', payload('b'), note('a'))).toBe('saved');
    expect(steps()).toEqual([['a', 'b'], ['a', 'b']]);
  });
});
