import type { QueryClient } from '@tanstack/react-query';
import { clearCollabRoomCaches } from './collabCache';
import { forgetUnlock } from './vault';

/**
 * Wipe everything the signed-in user left behind in this browser.
 *
 * Papyra is self-hosted and often shared — a family machine, a kiosk, a work
 * laptop — so "sign out" has to mean the next person sees nothing of the last
 * one. The server is correctly partitioned per user, but these client-side
 * stores outlive a sign-out and each leaks across accounts on their own:
 *
 *   - the React Query cache, which holds notes, tags, inbox and shares;
 *   - the service worker's cached API responses, readable offline.
 *
 * Unsent edits are not touched here: each belongs to one account, is sent only
 * by that account, and waits for it to sign in again (see lib/outbox). Signing
 * out on purpose asks about them first (see hooks/useSignOut).
 *
 * Call this on every path that ends a session, including an expired one.
 */
export async function clearSessionData(queryClient: QueryClient): Promise<void> {
  // Synchronous and first: it's what the UI reads, so clearing it before the
  // route change means no frame can paint the previous user's notes.
  queryClient.clear();
  // An open vault must not survive into the next person's session.
  forgetUnlock();

  navigator.serviceWorker?.controller?.postMessage({ type: 'papyra-clear-data' });

  // Offline copies of live shared notes (y-indexeddb, see lib/collabCache).
  clearCollabRoomCaches();
}
