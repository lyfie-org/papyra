import { describe, expect, it } from 'vitest';
import { dropDay, mergeJournalWrite, mergeNoteWrite, settleDay } from './outboxMerge';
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

  it('sends what another tab wrote before the text that replaces it', () => {
    const theirs = note('theirs');
    const merged = mergeNoteWrite(theirs, note('mine', { from: theirs.payload, forceSnapshot: true }));
    expect(merged.earlier?.map((step) => [step.payload.body, step.aside])).toEqual([['theirs', true]]);
    expect(merged.payload.body).toBe('mine');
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

  const other = day({ body: 'other tab', mood: 2 }, { baseHash: 'one', rev: 'other' });
  const mine = day({ body: 'mine' }, { baseHash: 'one', rev: 'mine', from: 'read' });

  it('keeps the text of another tab as a step of its own', () => {
    expect(mergeJournalWrite(other, mine, false)).toMatchObject({
      rev: 'mine', baseHash: 'one', patch: { body: 'mine', mood: 2 }, earlier: [{ body: 'other tab', baseHash: 'one', rev: 'other' }],
    });
  });

  it('replaces the text an edit was made on, wherever it waits', () => {
    expect(mergeJournalWrite(mine, day({ body: 'mine, 2' }, { from: 'mine' }), false).earlier).toBeUndefined();
    const both = mergeJournalWrite(mine, day({ body: 'other tab' }, { from: 'read', rev: 'other' }), false);
    const more = mergeJournalWrite(both, day({ body: 'mine, 2' }, { from: 'mine', rev: 'more' }), false);
    expect(more.earlier?.map((step) => step.body)).toEqual(['other tab']);
    expect(more.patch.body).toBe('mine, 2');
  });

  it('keeps every waiting text when only the mood changes', () => {
    const both = mergeJournalWrite(other, mine, false);
    expect(mergeJournalWrite(both, day({ mood: 5 }), false)).toMatchObject({ patch: { body: 'mine', mood: 5 }, earlier: [{ body: 'other tab' }] });
  });

  it('lets go only of the text that was sent', () => {
    const both = mergeJournalWrite(other, mine, false);
    const after = settleDay(both, 'other', 'two');
    expect(after).toMatchObject({ rev: 'mine', baseHash: 'one' });
    expect(after?.earlier).toBeUndefined();
    expect(settleDay(after!, 'mine', 'three')).toBeNull();
  });

  it('drops only the text the writer gave up', () => {
    const both = mergeJournalWrite(other, mine, false);
    expect(dropDay(both, 'mine')).toMatchObject({ patch: { body: 'other tab', mood: 2 }, rev: 'other' });
    expect(dropDay(both, 'other tab')).toMatchObject({ patch: { body: 'mine' }, rev: 'mine' });
    expect(dropDay(both, 'neither')).toBeUndefined();
    expect(dropDay(day({ body: 'mine' }), 'mine')).toBeNull();
  });
});
