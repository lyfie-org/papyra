import { queryClient } from './queryClient';

interface AuthSnapshot { state: string; user: { id: number } | null }

let lastOwner: string | null = null;

export function queueOwner(): string | null {
  const auth = queryClient.getQueryData<AuthSnapshot>(['auth']);
  if (auth?.state === 'authed' && auth.user) lastOwner = String(auth.user.id);
  return lastOwner;
}

export function forgetQueueOwner(): void {
  lastOwner = null;
}
