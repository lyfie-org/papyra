import { describe, expect, it } from 'vitest';
import { mergeJournalWrite, mergeNoteWrite } from './outboxMerge';
import type { JournalWriteEntry, OutboxEntry } from './outbox';

const note = (body: string, over: Partial<OutboxEntry> = {}): OutboxEntry => ({
  id: 'n', payload: { title: 'T', tags: [], color: null, pinned: false, archived: false, kind: 'note', body },
  queuedAt: '1', rev: body, ...over,
});
const day = (patch: JournalWriteEntry['patch'], over: Partial<JournalWriteEntry> = {}): JournalWriteEntry => ({
  date: '2026-10-25', patch, queuedAt: '1', rev: 'r', ...over,
});

describe('mergeNoteWrite', () => {
  it('keeps the first base and the promise to archive', () => {
    expect(mergeNoteWrite(note('a', { base: 'one', forceSnapshot: true }), note('b', { base: 'two' })))
      .toMatchObject({ base: 'one', forceSnapshot: true, rev: 'b', payload: { body: 'b' } });
  });

  it('does not let a live note’s details save replace text that never left', () => {
    const merged = mergeNoteWrite(note('typed offline'), note('placeholder', { collab: true }));
    expect(merged.payload.body).toBe('typed offline');
    expect(merged.collab).toBeUndefined();
  });

  it('clears an earlier refusal', () => {
    expect(mergeNoteWrite(note('a', { refused: { status: 400, reason: null, at: '1' } }), note('b')).refused).toBeUndefined();
  });

  it('lets a locked note be emptied on purpose', () => {
    expect(mergeNoteWrite(note('secret', { locked: true }), note('', { locked: true })).payload.body).toBe('');
  });
});

describe('mergeJournalWrite', () => {
  it('adds up the fields and keeps the first base', () => {
    expect(mergeJournalWrite(day({ mood: 2 }, { baseHash: 'one' }), day({ body: 'x' }, { baseHash: 'two' }), false))
      .toMatchObject({ patch: { mood: 2, body: 'x' }, baseHash: 'one' });
  });

  it('takes the newer base when the writer chose to replace what is there', () => {
    expect(mergeJournalWrite(day({ body: 'a' }, { baseHash: 'one' }), day({ body: 'a' }, { baseHash: 'two' }), true).baseHash).toBe('two');
  });
});
