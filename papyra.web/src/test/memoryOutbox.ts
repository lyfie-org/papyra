import type { JournalWriteEntry, OutboxEntry, Refusal } from '../lib/outbox';
import { mergeJournalWrite, mergeNoteWrite } from '../lib/outboxMerge';

export const notes = new Map<string, OutboxEntry>();
export const days = new Map<string, JournalWriteEntry>();

export const memoryOutbox = {
  queueWrite: async (entry: OutboxEntry) => {
    const stored = mergeNoteWrite(notes.get(entry.id), entry);
    notes.set(entry.id, stored);
    return stored;
  },
  pendingWrite: async (id: string) => notes.get(id),
  pendingWrites: async () => [...notes.values()].sort((a, b) => a.queuedAt.localeCompare(b.queuedAt)),
  settleWrite: async (id: string, rev: string | undefined, updated?: string) => {
    const now = notes.get(id);
    if (!now) return;
    if (now.rev === rev) notes.delete(id);
    else if (updated) notes.set(id, { ...now, base: updated });
  },
  refuseWrite: async (id: string, rev: string | undefined, refused: Refusal) => {
    const now = notes.get(id);
    if (now && now.rev === rev) notes.set(id, { ...now, refused });
  },
  retryWrite: async (id: string) => {
    const now = notes.get(id);
    if (now) notes.set(id, { ...now, refused: undefined });
  },
  removeWrite: async (id: string) => { notes.delete(id); },
  queueJournalWrite: async (entry: JournalWriteEntry, rebase = false) => {
    const stored = mergeJournalWrite(days.get(entry.date), entry, rebase);
    days.set(entry.date, stored);
    return stored;
  },
  pendingJournalWrite: async (date: string) => days.get(date),
  pendingJournalWrites: async () => [...days.values()].sort((a, b) => a.queuedAt.localeCompare(b.queuedAt)),
  settleJournalWrite: async (date: string, rev: string | undefined, baseHash?: string) => {
    const now = days.get(date);
    if (!now) return;
    if (now.rev === rev) days.delete(date);
    else if (baseHash) days.set(date, { ...now, baseHash });
  },
  refuseJournalWrite: async (date: string, rev: string | undefined, refused: Refusal) => {
    const now = days.get(date);
    if (now && now.rev === rev) days.set(date, { ...now, refused });
  },
  retryJournalWrite: async (date: string) => {
    const now = days.get(date);
    if (now) days.set(date, { ...now, refused: undefined });
  },
  removeJournalWrite: async (date: string) => { days.delete(date); },
  countWrites: async () => {
    const all = [...notes.values(), ...days.values()];
    const refused = all.filter((e) => e.refused).length;
    return { waiting: all.length - refused, refused };
  },
  clearWrites: async () => { notes.clear(); days.clear(); },
  writtenElsewhere: () => false,
};
