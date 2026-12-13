const KEY = 'papyra.resume';
const ALLOWED = ['/connect-clipper', '/share'];

export function rememberForSignIn(pathname: string, search: string): void {
  if (!ALLOWED.includes(pathname)) return;
  try { sessionStorage.setItem(KEY, pathname + search); } catch { return; }
}

export function pendingResume(): string | null {
  try {
    const to = sessionStorage.getItem(KEY);
    return to && ALLOWED.some((path) => to.startsWith(`${path}?`)) ? to : null;
  } catch {
    return null;
  }
}

export function clearResume(): void {
  try { sessionStorage.removeItem(KEY); } catch { return; }
}
