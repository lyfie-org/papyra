import { useCallback, useEffect, useRef, useSyncExternalStore } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { flushOutbox } from '../lib/notesApi';
import { flushJournalOutbox } from '../lib/journalApi';
import { getSyncState, refreshPending, setSync, subscribeSync, type SyncState } from '../lib/syncStatus';
import { checkServerVersion } from '../lib/serverVersion';
import { useJournalEnabled } from './useJournal';

// Read-only view of connectivity + outbox depth. Any component can subscribe.
export function useSyncState(): SyncState {
  return useSyncExternalStore(subscribeSync, getSyncState, getSyncState);
}

const RETRY_MS = 15_000;

/**
 * The sync engine. Mounted once (workspace shell): watches connectivity, drains
 * the outbox whenever the app is online with queued work, and refreshes the
 * notes cache after a successful drain so the grid shows what actually landed.
 */
export function useSyncEngine(): SyncState {
  const state = useSyncState();
  const queryClient = useQueryClient();
  const journalOn = useJournalEnabled();

  const chain = useRef<Promise<void>>(Promise.resolve());

  const replay = useCallback(async () => {
    if (!navigator.onLine || getSyncState().syncing) return;
    if (getSyncState().pending === 0) return;
    const { synced } = await flushOutbox();
    if (synced > 0) await queryClient.invalidateQueries({ queryKey: ['notes'] });
    // Days written offline in the journal go up the same way — unless the journal is off. The
    // server answers 404 to a switched-off journal and a 404 would throw the queued days away;
    // they wait, and go up the moment it is switched back on (this callback changes, so it re-runs).
    if (!journalOn) return;
    const days = await flushJournalOutbox();
    if (days.synced > 0) await queryClient.invalidateQueries({ queryKey: ['journal'] });
  }, [queryClient, journalOn]);

  const drain = useCallback(() => {
    chain.current = chain.current.then(replay, replay);
    return chain.current;
  }, [replay]);

  // Back online after an outage is when the server most likely changed under us
  // (an upgrade is a restart), so re-read its version with the rest of the catch-up.
  useEffect(() => {
    void checkServerVersion();
    let wasOnline = getSyncState().online;
    return subscribeSync(() => {
      const { online } = getSyncState();
      if (online && !wasOnline) void checkServerVersion();
      wasOnline = online;
    });
  }, []);

  useEffect(() => {
    void refreshPending();

    const goOnline = () => { setSync({ online: true }); void drain(); };
    const goOffline = () => setSync({ online: false });
    window.addEventListener('online', goOnline);
    window.addEventListener('offline', goOffline);
    const shown = () => { if (!document.hidden) void drain(); };
    document.addEventListener('visibilitychange', shown);

    // `online` only fires on a real interface change — the API can die while the
    // browser still believes it has a network, so retry on a slow timer too.
    const timer = window.setInterval(() => { void drain(); }, RETRY_MS);
    void drain();

    return () => {
      window.removeEventListener('online', goOnline);
      window.removeEventListener('offline', goOffline);
      document.removeEventListener('visibilitychange', shown);
      window.clearInterval(timer);
    };
  }, [drain]);

  return state;
}
