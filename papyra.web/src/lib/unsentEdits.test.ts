// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { OutboxEntry } from './outbox';
import { memoryOutbox, notes } from '../test/memoryOutbox';

vi.mock('./outbox', () => memoryOutbox);
vi.mock('./queueOwner', () => ({ queueOwner: () => '7' }));

const { putNote, flushOutbox } = await import('./notesApi');
const { getSyncState, setSync } = await import('./syncStatus');

const payload = (body: string) => ({
  title: 'T', tags: [], color: null, pinned: false, archived: false, kind: 'note' as const, body,
});
const entry = (id: string, body: string, at = '1'): OutboxEntry => ({
  id, payload: payload(body), base: '2026-01-01T00:00:00Z', queuedAt: at, rev: `rev-${id}-${body}`,
});
const json = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

type Put = (id: string, body: string, init: RequestInit) => Response | Promise<Response>;
let accountId = 7;
let versions: string[];

function server(put: Put, list: () => unknown[] | Promise<unknown[]> = () => []) {
  vi.stubGlobal('fetch', async (url: string, init?: RequestInit) => {
    if (url === '/api/auth/me') return json({ id: accountId });
    if (url === '/api/notes') return json(await list());
    const sent = JSON.parse(String(init?.body)) as { body: string };
    if (url.endsWith('/snapshots')) { versions.push(sent.body); return json({ id: 'v1' }); }
    return put(url.split('/').pop()!, sent.body, init!);
  });
}

beforeEach(() => {
  notes.clear();
  versions = [];
  accountId = 7;
  setSync({ online: true, pending: 0, attention: 0, authRequired: false, syncing: false });
});
afterEach(() => vi.unstubAllGlobals());

describe('an edit the server refuses', () => {
  it.each([400, 404, 410, 413, 422])('stays on this device after a %i, with the reason', async (status) => {
    notes.set('n', entry('n', 'mine'));
    server(() => json({ error: 'No room.' }, status));
    await flushOutbox();
    expect(notes.get('n')).toMatchObject({ payload: { body: 'mine' }, refused: { status, reason: 'No room.' } });
    expect(getSyncState()).toMatchObject({ pending: 0, attention: 1 });
  });

  it('does not hold up the edits behind it, and is not sent again by itself', async () => {
    notes.set('bad', entry('bad', 'x', '1'));
    notes.set('good', entry('good', 'y', '2'));
    const sent: string[] = [];
    server((id) => { sent.push(id); return id === 'bad' ? json({}, 413) : json({}); });
    expect((await flushOutbox()).synced).toBe(1);
    await flushOutbox();
    expect(sent).toEqual(['bad', 'good']);
    expect([...notes.keys()]).toEqual(['bad']);
  });

  it('is kept when it was typed online too', async () => {
    server(() => json({ error: 'Too many tags.' }, 400));
    expect(await putNote('n', payload('mine'))).toBe('refused');
    expect(notes.get('n')).toMatchObject({ payload: { body: 'mine' }, refused: { reason: 'Too many tags.' } });
  });

  it('goes up once a later edit is accepted', async () => {
    notes.set('n', { ...entry('n', 'mine'), refused: { status: 400, reason: null, at: '1' } });
    server(() => json({}));
    expect(await putNote('n', payload('fixed'))).toBe('saved');
    expect(notes.size).toBe(0);
  });

  it('treats a proxy’s own 404 as the server being away', async () => {
    notes.set('n', entry('n', 'mine'));
    server(() => new Response('404 page not found', { status: 404, headers: { 'Content-Type': 'text/plain' } }));
    await flushOutbox();
    expect(notes.get('n')?.refused).toBeUndefined();
    expect(getSyncState().online).toBe(false);
  });
});

describe('edits that overlap', () => {
  it('keeps an edit queued while an older one is uploading', async () => {
    notes.set('n', entry('n', 'old'));
    server(async (_id, body) => {
      if (body === 'old') {
        setSync({ online: false });
        await putNote('n', payload('newer'));
      }
      return json({ updated: '2026-03-03T00:00:00Z' });
    });
    await flushOutbox();
    expect(notes.get('n')).toMatchObject({ payload: { body: 'newer' }, base: '2026-03-03T00:00:00Z' });
  });

  it('never lands an older queued edit on top of a newer save', async () => {
    notes.set('n', entry('n', 'old'));
    let disk = '';
    let typed = false;
    server((_id, body) => { disk = body; return json({}); }, async () => {
      if (!typed) { typed = true; await putNote('n', payload('newer')); }
      return [];
    });
    await flushOutbox();
    expect(disk).toBe('newer');
    expect(notes.size).toBe(0);
  });

  it('sends saves of one note in the order they were typed', async () => {
    const landed: string[] = [];
    server(async (_id, body) => {
      await new Promise((r) => setTimeout(r, body === 'one' ? 30 : 1));
      landed.push(body);
      return json({});
    });
    await Promise.all([putNote('n', payload('one')), putNote('n', payload('two'))]);
    expect(landed.at(-1)).toBe('two');
    expect(notes.size).toBe(0);
  });

  it('has the text on this device before the server answers', async () => {
    let during: string | undefined;
    server(() => { during = notes.get('n')?.payload.body; return json({}); });
    await putNote('n', payload('mine'));
    expect(during).toBe('mine');
  });

  it('writes no copy of a locked note while the server is there', async () => {
    let during = true;
    server(() => { during = notes.has('n'); return json({}); });
    expect(await putNote('n', payload('secret'), undefined, { locked: true })).toBe('saved');
    expect(during).toBe(false);
    expect(notes.size).toBe(0);
  });

  it('does not lose a locked note’s waiting text to a pin on its card', async () => {
    setSync({ online: false });
    await putNote('n', payload('secret'), undefined, { locked: true });
    await putNote('n', { ...payload(''), pinned: true });
    expect(notes.get('n')).toMatchObject({ locked: true, payload: { body: 'secret', pinned: true } });
  });
});

describe('one bad answer', () => {
  it('does not stop the other notes from uploading', async () => {
    notes.set('a', entry('a', 'x', '1'));
    notes.set('b', entry('b', 'y', '2'));
    server((id) => (id === 'a' ? json({ code: 'other' }, 409) : json({})));
    expect((await flushOutbox()).synced).toBe(1);
    expect([...notes.keys()]).toEqual(['a']);
    expect(notes.get('a')?.refused).toBeUndefined();
  });

  it('uploads nothing while the notes cannot be read', async () => {
    notes.set('n', entry('n', 'mine'));
    const put = vi.fn(() => json({}));
    vi.stubGlobal('fetch', async (url: string) => {
      if (url === '/api/auth/me') return json({ id: 7 });
      if (url === '/api/notes') return json({}, 500);
      return put();
    });
    await flushOutbox();
    expect(put).not.toHaveBeenCalled();
    expect(notes.size).toBe(1);
  });
});

describe('another account on this browser', () => {
  it('never receives the queued edits', async () => {
    notes.set('n', entry('n', 'mine'));
    accountId = 8;
    const put = vi.fn(() => json({}));
    server(put);
    await flushOutbox();
    expect(put).not.toHaveBeenCalled();
    expect(notes.size).toBe(1);
  });
});

describe('a note somebody has open live', () => {
  const live = (_id: string, _body: string, init: RequestInit) =>
    ((init.headers as Record<string, string>)['X-Papyra-Collab'] ? json({}) : json({ code: 'collab_active' }, 409));

  it('gets the offline text into History before only the details are saved', async () => {
    notes.set('n', entry('n', 'typed on a train'));
    server(live);
    expect((await flushOutbox()).conflicts).toEqual(['T']);
    expect(versions).toEqual(['typed on a train']);
    expect(getSyncState().keptInHistory).toMatchObject({ id: 'n', title: 'T' });
    expect(notes.size).toBe(0);
  });

  it('keeps the edit queued when History could not take it', async () => {
    notes.set('n', entry('n', 'typed on a train'));
    vi.stubGlobal('fetch', async (url: string, init?: RequestInit) => {
      if (url === '/api/auth/me') return json({ id: 7 });
      if (url === '/api/notes') return json([]);
      if (url.endsWith('/snapshots')) return json({}, 500);
      return live('n', '', init!);
    });
    await flushOutbox();
    expect(notes.get('n')?.payload.body).toBe('typed on a train');
  });
});
