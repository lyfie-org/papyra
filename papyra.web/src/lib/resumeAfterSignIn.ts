const KEY = 'papyra.resume';
const ALLOWED = '/connect-clipper';

export function rememberForSignIn(pathname: string, search: string): void {
  if (pathname !== ALLOWED) return;
  try { sessionStorage.setItem(KEY, pathname + search); } catch { return; }
}

export function pendingResume(): string | null {
  try {
    const to = sessionStorage.getItem(KEY);
    return to?.startsWith(`${ALLOWED}?`) ? to : null;
  } catch {
    return null;
  }
}

export function clearResume(): void {
  try { sessionStorage.removeItem(KEY); } catch { return; }
}
