import type { JournalWriteEntry, OutboxEntry } from './outbox';

export function mergeNoteWrite(prior: OutboxEntry | undefined, next: OutboxEntry): OutboxEntry {
  if (!prior) return next;
  const unsentText = !prior.collab;
  const withheld = !!prior.locked && !next.locked && next.payload.body === '';
  const keepText = unsentText && (!!next.collab || withheld);
  const { collab, ...rest } = next;
  return {
    ...rest,
    ...(collab && !unsentText ? { collab } : {}),
    ...(next.locked || (keepText && prior.locked) ? { locked: true } : {}),
    ...(next.forceSnapshot || prior.forceSnapshot ? { forceSnapshot: true } : {}),
    base: prior.base,
    payload: keepText ? { ...next.payload, body: prior.payload.body } : next.payload,
  };
}

export function mergeJournalWrite(
  prior: JournalWriteEntry | undefined, next: JournalWriteEntry, rebase: boolean,
): JournalWriteEntry {
  if (!prior) return next;
  return {
    ...next,
    ...(next.locked || prior.locked ? { locked: true } : {}),
    patch: { ...prior.patch, ...next.patch },
    baseHash: rebase ? next.baseHash : prior.baseHash ?? next.baseHash,
  };
}
