import { mediaMetaStore } from '../lib/mediaMeta';
import { MEDIA_TEXT_KEY } from '../lib/voiceText';
import { useEffect, useState } from 'react';
import { HubConnectionBuilder, HubConnectionState, type HubConnection } from '@microsoft/signalr';
import { useQueryClient } from '@tanstack/react-query';
import { useFocus } from './useFocus';
import { setSync } from '../lib/syncStatus';
import { IMPORT_STATUS_KEY, type ImportStatus } from './useImportStatus';
import { ORDER_KEY } from './useNoteOrder';
import { RESUME_EVENT } from '../lib/resume';
import { withBase } from '../lib/basePath';
import { setLiveConnection } from '../lib/liveConnection';

export type ServerStatus = 'online' | 'offline';

/** Ceiling for reconnect backoff, and the fixed retry beat once it's reached. */
const RECONNECT_CAP_MS = 15_000;

// Global real-time bridge: connect to /hubs/notes, and on any external note event
// refresh the grid. In focus mode the refresh is buffered (see useFocus) so a remote
// sync never re-hydrates the grid mid-edit. The connection state drives the sidebar
// "Server Online/Offline" telemetry dot.
export function useSignalR(): ServerStatus {
  const queryClient = useQueryClient();
  const { onExternalUpdate } = useFocus();
  // The browser demo has no server and therefore no hub, so it is online from
  // the first paint — set here rather than in the effect below, which would be a
  // needless second render (and trips react-hooks/set-state-in-effect).
  const [status, setStatus] = useState<ServerStatus>(
    import.meta.env.VITE_DEMO ? 'online' : 'offline',
  );

  useEffect(() => {
    // Without this the demo would retry a websocket that can never open, every
    // 15 seconds, forever. The hub is the only network dependency in the app that
    // isn't a fetch, so it's the only one the demo has to stub.
    if (import.meta.env.VITE_DEMO) {
      setSync({ online: true });
      return;
    }

    const connection: HubConnection = new HubConnectionBuilder()
      .withUrl(withBase('/hubs/notes'))
      // The stock policy gives up after ~60s. A self-hosted server can easily be
      // down longer than that (an image upgrade, a laptop asleep) and the app
      // would then sit there claiming "offline" until a manual reload. Back off
      // to 15s and keep trying forever.
      .withAutomaticReconnect({
        nextRetryDelayInMilliseconds: (ctx) =>
          Math.min(1000 * 2 ** ctx.previousRetryCount, RECONNECT_CAP_MS),
      })
      .build();

    const invalidateConflicts = () => queryClient.invalidateQueries({ queryKey: ['conflicts'] });

    // Note events go through the focus buffer; conflicts always refresh their banner.
    connection.on('NoteCreated', onExternalUpdate);
    connection.on('NoteUpdated', onExternalUpdate);
    connection.on('NoteDeleted', onExternalUpdate);
    // Sync conflict copies appear/resolve out of band; refresh the grid banners.
    connection.on('NoteConflict', invalidateConflicts);
    connection.on('ConflictResolved', invalidateConflicts);
    connection.on('MediaTextReady', (e: { name?: string }) => {
      if (!e?.name) return;
      void queryClient.invalidateQueries({ queryKey: [...MEDIA_TEXT_KEY, e.name] });
      mediaMetaStore('/api/media').refresh(e.name);
    });
    // Sharing is cross-user: another account shared, upgraded, revoked or
    // answered a request, or mentioned us. Refresh the surfaces that show it
    // (rail, Shared with me, inbox) in place rather than on the next reload.
    // Someone commented, replied, reacted or resolved on a note we can see.
    // Only the open note's thread list is mounted, so this refetches one query.
    connection.on('CommentsChanged', () => {
      void queryClient.invalidateQueries({ queryKey: ['comments'] });
    });
    connection.on('SharesChanged', () => {
      void queryClient.invalidateQueries({ queryKey: ['shares', 'incoming'] });
      void queryClient.invalidateQueries({ queryKey: ['notifications'] });
    });
    // A note shared with us was saved (by its live room or anyone else): the
    // Shared-with-me cards show its text. An open live note ignores this — its
    // content arrives through the room.
    // Someone opened one of our share links: the share dialog's "views 2/5".
    connection.on('ShareViewed', (e: { noteId?: string }) => {
      if (e?.noteId) void queryClient.invalidateQueries({ queryKey: ['shares', e.noteId], exact: true });
    });
    connection.on('SharedNoteUpdated', () => {
      void queryClient.invalidateQueries({ queryKey: ['shares', 'incoming'], exact: true });
    });
    // An admin disabled this account: re-ask who we are, which lands on the
    // sign-in page with the reason instead of waiting for the next save to fail.
    // Promoted or demoted: the same re-read shows or hides Administration.
    const recheckAccount = () => { void queryClient.invalidateQueries({ queryKey: ['auth'] }); };
    connection.on('AccountDisabled', recheckAccount);
    connection.on('AccountChanged', recheckAccount);
    // The bell: mentions, shares, requests and their answers.
    connection.on('NotificationsChanged', () => {
      void queryClient.invalidateQueries({ queryKey: ['notifications'] });
    });

    // Import progress lives in the query cache (not the Settings page) so the bar
    // survives navigating away. A finished import has rewritten drag positions too:
    // refetch them, or the next drag would PUT a stale map over the import's.
    connection.on('ImportProgress', (status: ImportStatus) => {
      queryClient.setQueryData(IMPORT_STATUS_KEY, status);
      // (Notes themselves refresh via NoteCreated/NoteUpdated, through the focus buffer.)
      if (status.done) void queryClient.invalidateQueries({ queryKey: ORDER_KEY });
    });

    // The hub is the most sensitive reachability signal we have — it notices the
    // API dying while the browser still thinks it has a network. Mirror it into
    // the sync store so the outbox drains the moment the server comes back.
    const publish = (online: boolean) => { setLiveConnection(online ? connection.connectionId : null); setStatus(online ? 'online' : 'offline'); setSync({ online }); };

    connection.onreconnecting(() => publish(false));
    let missed = false;
    connection.onreconnected(() => { publish(true); onExternalUpdate(); });

    let cancelled = false;
    let retry: ReturnType<typeof setTimeout> | undefined;

    // The automatic policy only covers a connection that came up once; a start
    // that never succeeded (server down when the tab opened) has to be retried
    // here, or the app stays "offline" forever after the API comes back.
    const connect = () => {
      if (cancelled || connection.state !== HubConnectionState.Disconnected) return;
      connection
        .start()
        .then(() => {
          if (cancelled) return;
          publish(true);
          if (missed) onExternalUpdate();
          missed = false;
        })
        .catch(() => {
          if (cancelled) return;
          publish(false);
          missed = true;
          retry = setTimeout(connect, RECONNECT_CAP_MS);
        });
    };

    connection.onclose(() => {
      publish(false);
      missed = true;
      retry = setTimeout(connect, RECONNECT_CAP_MS);
    });

    connect();

    // Back from the background (see lib/resume): the socket most likely died
    // while the page was frozen, so reconnect now rather than wait out the
    // backoff, and re-read notes — through the focus buffer, like any remote change.
    const onResume = () => {
      if (cancelled) return;
      if (connection.state === HubConnectionState.Disconnected) {
        if (retry) clearTimeout(retry);
        connect();
      }
      onExternalUpdate();
    };
    window.addEventListener(RESUME_EVENT, onResume);

    return () => {
      cancelled = true;
      window.removeEventListener(RESUME_EVENT, onResume);
      if (retry) clearTimeout(retry);
      if (connection.state !== HubConnectionState.Disconnected) {
        void connection.stop();
      }
    };
  }, [queryClient, onExternalUpdate]);

  return status;
}
