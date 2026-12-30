import type { JournalWriteEntry, NoteState, NoteStep, OutboxEntry, Refusal } from './outbox';

export function stateOf(note: NoteState): NoteState {
  const { title, tags, color, pinned, archived, kind, body } = note;
  return { title, tags, color, pinned, archived, kind, body };
}

function sameState(a: NoteState, b: NoteState, withText: boolean): boolean {
  return a.title === b.title && (a.color || null) === (b.color || null) && a.pinned === b.pinned
    && a.archived === b.archived && a.kind === b.kind
    && a.tags.length === b.tags.length && a.tags.every((tag, i) => tag === b.tags[i])
    && (!withText || a.body === b.body);
}

function stepOf(entry: OutboxEntry, aside: boolean): NoteStep {
  const { payload, from, created, collab, trashed, rev } = entry;
  return {
    payload, rev,
    ...(from ? { from } : {}), ...(created ? { created } : {}), ...(collab ? { collab } : {}),
    ...(trashed ? { trashed } : {}), ...(aside ? { aside } : {}),
  };
}

export function mergeNoteWrite(prior: OutboxEntry | undefined, next: OutboxEntry): OutboxEntry {
  if (!prior) return next;
  if (next.replace) return { ...next, base: prior.base };
  const unsentText = !prior.collab;
  const withheld = next.payload.body === '' && !next.locked && (!!prior.locked || !!next.withheld);
  const keepText = unsentText && (!!next.collab || withheld);
  const { collab, from, created: _created, earlier: _earlier, ...rest } = next;
  void _created;
  void _earlier;
  const merged: OutboxEntry = {
    ...rest,
    ...(collab && !unsentText ? { collab } : {}),
    ...(next.locked || (keepText && prior.locked) ? { locked: true } : {}),
    ...(next.forceSnapshot || prior.forceSnapshot ? { forceSnapshot: true } : {}),
    base: prior.base,
    payload: keepText ? { ...next.payload, body: prior.payload.body } : next.payload,
  };
  if (next.locked || prior.locked) return merged;

  const textMatters = !next.collab && !prior.collab && !withheld;
  const follows = !from || sameState(from, prior.payload, textMatters);
  if (follows && !prior.attempted) {
    if (prior.created) merged.created = true;
    else if (prior.from) merged.from = prior.collab && !next.collab && from ? { ...prior.from, body: from.body } : prior.from;
    if (prior.earlier) merged.earlier = prior.earlier;
    if (prior.trashed) merged.trashed = true;
    return merged;
  }
  const start = from ?? stateOf(prior.payload);
  return {
    ...merged,
    from: keepText ? { ...start, body: prior.payload.body } : start,
    earlier: [...(prior.earlier ?? []), stepOf(prior, !follows)],
  };
}

export function attemptNote(now: OutboxEntry | undefined): OutboxEntry | undefined {
  return now && !now.attempted && !now.earlier?.length ? { ...now, attempted: true } : undefined;
}

export function settleNote(now: OutboxEntry | undefined, rev: string | undefined, updated?: string): OutboxEntry | null | undefined {
  if (!now) return undefined;
  if (now.rev === rev && !now.earlier?.length) return null;
  const earlier = now.earlier?.filter((step) => step.rev !== rev);
  return { ...now, ...(updated ? { base: updated } : {}), earlier: earlier?.length ? earlier : undefined };
}

export function refuseNote(now: OutboxEntry | undefined, rev: string | undefined, refused: Refusal): OutboxEntry | undefined {
  if (!now) return undefined;
  if (now.rev === rev) return { ...now, refused, attempted: undefined };
  const at = now.earlier?.findIndex((step) => step.rev === rev) ?? -1;
  if (at < 0) return undefined;
  const steps = now.earlier!;
  const step = steps[at];
  if (step.aside) return { ...now, refused };
  const start = { from: step.from, created: step.created };
  const rest = steps.filter((_, i) => i !== at).map((s, i) => (i === at ? { ...s, ...start } : s));
  return { ...now, ...(at === steps.length - 1 ? start : {}), earlier: rest.length ? rest : undefined };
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
