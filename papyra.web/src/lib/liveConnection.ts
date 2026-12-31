export const CONNECTION_HEADER = 'X-Papyra-Connection';

let current: string | null = null;

export function setLiveConnection(id: string | null | undefined): void {
  current = id ?? null;
}

const CHANGES = /^\/api\/notes(?:\/|$)/;

export function installSenderMark(): void {
  if (typeof window === 'undefined' || typeof window.fetch !== 'function') return;
  const original = window.fetch.bind(window);
  window.fetch = (input, init) => {
    const method = init?.method?.toUpperCase() ?? 'GET';
    if (!current || typeof input !== 'string' || method === 'GET' || !CHANGES.test(input)) return original(input, init);
    const headers = new Headers(init?.headers);
    headers.set(CONNECTION_HEADER, current);
    return original(input, { ...init, headers });
  };
}
