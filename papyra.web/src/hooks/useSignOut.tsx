import { useCallback, useState, type ReactNode } from 'react';
import { useNavigate } from 'react-router-dom';
import { useQueryClient } from '@tanstack/react-query';
import SignOutDialog from '../components/SignOutDialog';
import { useT } from '../i18n/store';
import { clearWrites } from '../lib/outbox';
import { forgetQueueOwner } from '../lib/queueOwner';
import { clearSessionData } from '../lib/session';
import { refreshPending } from '../lib/syncStatus';
import { useToast } from '../lib/toastContext';
import { sendBeforeLeaving, type UnsentItem } from '../lib/unsent';

export function useSignOut(): { signOut: () => Promise<void>; signOutDialog: ReactNode } {
  const t = useT();
  const navigate = useNavigate();
  const queryClient = useQueryClient();
  const { toast } = useToast();
  const [unsent, setUnsent] = useState<UnsentItem[] | null>(null);

  const leave = useCallback(async () => {
    const res = await fetch('/api/auth/logout', { method: 'POST' }).catch(() => null);
    if (!res || (!res.ok && res.status !== 401)) {
      toast(t('signOut.failed'));
      return;
    }
    await clearWrites().catch(() => undefined);
    await refreshPending();
    await clearSessionData(queryClient);
    forgetQueueOwner();
    queryClient.setQueryData(['auth'], { state: 'login', user: null });
    navigate('/login', { replace: true });
  }, [navigate, queryClient, t, toast]);

  const signOut = useCallback(async () => {
    const left = await sendBeforeLeaving();
    if (left.length > 0) setUnsent(left);
    else await leave();
  }, [leave]);

  return {
    signOut,
    signOutDialog: unsent && <SignOutDialog items={unsent} onStay={() => setUnsent(null)} onLeave={leave} />,
  };
}
