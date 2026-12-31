import type { JournalStep, JournalWriteEntry, NoteState, NoteStep, OutboxEntry, Refusal } from './outbox';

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
  if (follows && !prior.attempted && !next.forceSnapshot) {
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
    earlier: [...(prior.earlier ?? []), stepOf(prior, !follows || !!next.forceSnapshot)],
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
  const { body } = next.patch;
  const replaced = prior.patch.body;
  const apart = body !== undefined && replaced !== undefined && next.from !== undefined && next.from !== replaced && body !== replaced;
  const earlier: JournalStep[] = (prior.earlier ?? []).filter((step) => body === undefined || (step.body !== next.from && step.body !== body));
  if (apart) earlier.push({ body: replaced, baseHash: prior.baseHash, rev: prior.rev });
  return {
    ...next,
    ...(next.locked || prior.locked ? { locked: true } : {}),
    ...(next.forceSnapshot || prior.forceSnapshot ? { forceSnapshot: true } : {}),
    patch: { ...prior.patch, ...next.patch },
    baseHash: rebase || apart ? next.baseHash : prior.baseHash ?? next.baseHash,
    earlier: earlier.length ? earlier : undefined,
  };
}

function withoutStep(now: JournalWriteEntry, gone: (step: JournalStep) => boolean): JournalWriteEntry {
  const earlier = now.earlier?.filter((step) => !gone(step));
  return { ...now, earlier: earlier?.length ? earlier : undefined };
}

export function settleDay(now: JournalWriteEntry | undefined, rev: string | undefined, baseHash?: string): JournalWriteEntry | null | undefined {
  if (!now) return undefined;
  if (now.rev === rev) return null;
  if (now.earlier?.some((step) => step.rev === rev)) return withoutStep(now, (step) => step.rev === rev);
  return baseHash ? { ...now, baseHash } : undefined;
}

export function dropDay(now: JournalWriteEntry | undefined, body: string): JournalWriteEntry | null | undefined {
  if (!now) return undefined;
  if (now.earlier?.some((step) => step.body === body)) return withoutStep(now, (step) => step.body === body);
  if (now.patch.body !== body) return undefined;
  const last = now.earlier?.at(-1);
  if (!last) return null;
  return {
    ...withoutStep(now, (step) => step === last),
    patch: { ...now.patch, body: last.body }, baseHash: last.baseHash, rev: last.rev, from: undefined, refused: undefined,
  };
}
