import { useCallback, useEffect, useLayoutEffect, useRef, useState } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import type { Note } from '../types/note';
import { putNote, type EditStart } from '../lib/notesApi';

export type SaveStatus = 'idle' | 'saving' | 'saved' | 'queued' | 'held' | 'refused';

// Draft = the editable surface of a note. Tags/color/pinned ride along unchanged
// so a body/title save never clobbers frontmatter the editor doesn't touch.
export interface Draft {
  title: string;
  body: string;
}

const DEBOUNCE_MS = 1500;

// Tracks isDirty and debounces a PUT 1.5s after the last edit. No Save button —
// the disk is the source of truth, so a save just flushes the draft through the
// atomic markdown engine and re-validates the notes cache.
/**
 * `getDraft` reads the draft without touching the document — it runs on every
 * remote-update check, so it must stay side-effect free. `getSaveDraft` is the
 * write path's version and MAY mutate (Papyra stamps block anchors there), so it
 * is called only when a revision is actually being persisted.
 */
export function useAutoSave(
  note: Note,
  getDraft: () => Draft,
  getSaveDraft?: () => Draft,
  /**
   * Runs after a revision reaches the server, with the body it replaced. Used to
   * notice what changed *between* revisions — a name that appeared in this save
   * and not the last one. Skipped for a queued (offline) write: the change is
   * real but the follow-up work needs the network, and it will be noticed on the
   * save that eventually lands.
   */
  onSaved?: (priorBody: string, nextBody: string) => void,
  /**
   * The note is open in a live room: saves carry metadata only (title) and the
   * collab header, so the server keeps the room's body. Read at save time.
   */
  isCollab?: () => boolean,
  /** A save went out over a held revision (see `hold`), which is now resolved. */
  onOverwrote?: () => void,
  isNew?: () => boolean,
) {
  const [status, setStatus] = useState<SaveStatus>('idle');
  // isDirty drives caret protection: a remote update may only overwrite the
  // editor while the local draft is clean (see Sprint 5.2 conflict handling).
  const [isDirty, setIsDirty] = useState(false);
  const queryClient = useQueryClient();

  const timer = useRef<ReturnType<typeof setTimeout> | null>(null);
  // Last values flushed to disk — guards against redundant PUTs (e.g. the editor
  // normalising markdown on open shouldn't masquerade as a user edit). Also the
  // baseline used to recognise our own write echoing back through the cache.
  const saved = useRef<Draft>({ title: note.title, body: note.body });
  const origin = useRef(note.body);
  // A revision the editor hasn't adopted is on disk (NoteEditor's "modified
  // externally" banner). Autosave stands down until the person chooses — saving
  // now would replace that revision before they had. A save that still goes out
  // (Overwrite with Local, or closing with the banner up) asks the server to
  // archive the revision first, so History keeps it whatever the throttle says.
  const held = useRef(false);
  const theirs = useRef<Draft | undefined>(undefined);

  /**
   * `overwrite`: write even if the draft matches the last save — the person chose
   * their text over a held revision, so the file must end up holding it.
   */
  const flush = useCallback(async (opts?: { overwrite?: boolean }) => {
    // Check the RAW (unstamped) draft first. getSaveDraft() may stamp block
    // anchors onto every un-anchored block, and a never-anchored note's stamped
    // text always differs from its on-disk (unstamped) baseline — so checking
    // the stamped draft here would call a genuine no-op edit "dirty" purely
    // because flush() ran (e.g. on close, or opening version history), and
    // silently rewrite + re-date a note the user never touched.
    const raw = getDraft();
    if (!(opts?.overwrite && held.current)
        && raw.title === saved.current.title && raw.body === saved.current.body) {
      setIsDirty(false);
      return; // nothing actually changed
    }

    const draft = (getSaveDraft ?? getDraft)();
    const overwriting = held.current;

    const from = (opts?.overwrite && overwriting && theirs.current) || { title: saved.current.title, body: origin.current };
    const start: EditStart = isNew?.() ? 'new' : { ...note, title: from.title, body: from.body };
    const text = draft.body === saved.current.body ? origin.current : draft.body;

    const before = { saved: saved.current, origin: origin.current };
    const priorBody = before.saved.body;
    saved.current = draft;
    origin.current = text;

    setStatus('saving');
    // putNote parks the write in the offline outbox rather than throwing when
    // the API is unreachable, so a disconnection never costs the user keystrokes.
    const outcome = await putNote(
      note.id,
      {
        title: draft.title,
        tags: note.tags,
        color: note.color,
        pinned: note.pinned,
        archived: note.archived,
        kind: note.kind,
        body: text,
      },
      start,
      { collab: !!isCollab?.(), forceSnapshot: overwriting, locked: !!note.secure },
    ).catch((err: unknown) => {
      if (saved.current === draft) {
        saved.current = before.saved;
        origin.current = before.origin;
      }
      throw err;
    });

    const now = getDraft();
    if (now.title === saved.current.title && now.body === saved.current.body) setIsDirty(false);
    if (saved.current === draft) setStatus(outcome);
    if (overwriting) {
      held.current = false;
      onOverwrote?.();
    }
    if (outcome === 'saved' && !isCollab?.()) onSaved?.(priorBody, draft.body);
    // Our own write is logged in the Write-Ring server-side (no broadcast echo),
    // so refresh the grid's snapshot ourselves. A queued write refreshes too —
    // the read path merges the outbox back over the server snapshot.
    queryClient.invalidateQueries({ queryKey: ['notes'] });
  }, [getDraft, getSaveDraft, onSaved, note, queryClient, isCollab, onOverwrote, isNew]);

  // Mark dirty: reset the debounce window on every keystroke (reset-on-new).
  // While held, nothing is scheduled: the edit waits for the person's choice.
  const bump = useCallback(() => {
    setIsDirty(true);
    if (timer.current) clearTimeout(timer.current);
    timer.current = null;
    if (held.current) {
      setStatus('held');
      return;
    }
    timer.current = setTimeout(() => {
      if (!held.current) void flush();
    }, DEBOUNCE_MS);
  }, [flush]);

  // Hold (or release) autosave over a revision the editor hasn't adopted. Holding
  // also cancels a save already scheduled from keystrokes typed just before.
  const hold = useCallback((on: boolean, version?: Draft) => {
    held.current = on;
    theirs.current = on ? version : undefined;
    if (on) {
      if (timer.current) clearTimeout(timer.current);
      timer.current = null;
      setStatus('held');
    } else {
      setStatus((s) => (s === 'held' ? 'idle' : s));
    }
  }, []);

  // Re-baseline to a known-on-disk draft without writing (used when the editor
  // adopts a remote update). Cancels any pending save and clears the dirty flag.
  // Adopting is also the one way to resolve a hold without writing.
  const reset = useCallback((draft: Draft, serverText = draft.body) => {
    if (timer.current) clearTimeout(timer.current);
    timer.current = null;
    held.current = false;
    saved.current = draft;
    origin.current = serverText;
    setIsDirty(false);
    setStatus('idle');
  }, []);

  // Flush any pending edit on unmount (e.g. the editor modal closing) so closing
  // a note never drops the last keystrokes. flush is a no-op when already clean,
  // so the redundant call after an explicit close is harmless. Held in a ref so
  // this runs only on the real unmount, not whenever flush's identity changes.
  // Leaving with a hold up saves too (archiving the held revision): the person's
  // words are the one copy that exists nowhere else.
  const flushRef = useRef(flush);
  useLayoutEffect(() => {
    flushRef.current = flush;
  }, [flush]);
  useEffect(() => () => {
    if (timer.current || held.current) {
      if (timer.current) clearTimeout(timer.current);
      void flushRef.current();
    }
  }, []);

  const isHeld = useCallback(() => held.current, []);

  return { status, isDirty, bump, reset, flush, hold, isHeld, savedRef: saved, originRef: origin };
}
