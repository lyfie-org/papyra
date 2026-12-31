import { flushOutbox, fetchNotesMerged, putNote } from '../src/lib/notesApi';
import { flushJournalOutbox, saveEntry } from '../src/lib/journalApi';
import { pendingJournalWrites, pendingWrites } from '../src/lib/outbox';
import { queryClient } from '../src/lib/queryClient';
import { getSyncState, setSync } from '../src/lib/syncStatus';

const probe = {
  signIn: (id: number) => { queryClient.setQueryData(['auth'], { state: 'authed', user: { id } }); },
  flushOutbox, flushJournalOutbox, fetchNotesMerged, putNote, saveEntry, pendingWrites, pendingJournalWrites, getSyncState, setSync,
};

export type SyncProbe = typeof probe;
(globalThis as unknown as { probe: SyncProbe }).probe = probe;
