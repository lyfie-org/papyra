// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import LoginPage from './LoginPage';

const json = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

function stubServer(meStatus: number) {
  const calls: string[] = [];
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
    const url = String(input);
    calls.push(url);
    if (url.includes('/api/auth/providers')) return json({ sso: false });
    if (url.includes('/api/auth/login')) return json({ id: 1, username: 'owner' });
    if (url.includes('/api/auth/me')) return json({}, meStatus);
    return json({});
  }));
  return calls;
}

function mount() {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const view = render(
    <QueryClientProvider client={client}>
      <MemoryRouter initialEntries={['/login']}>
        <Routes>
          <Route path="/login" element={<LoginPage />} />
          <Route path="/" element={<p>notes home</p>} />
        </Routes>
      </MemoryRouter>
    </QueryClientProvider>,
  );
  const [username] = view.container.querySelectorAll<HTMLInputElement>('input[autocomplete="username"]');
  const password = view.container.querySelector<HTMLInputElement>('input[type="password"]')!;
  fireEvent.change(username, { target: { value: 'owner' } });
  fireEvent.change(password, { target: { value: 'secret' } });
  fireEvent.click(screen.getByRole('button', { name: /sign in/i }));
}

const setSecureContext = (value: boolean) =>
  Object.defineProperty(window, 'isSecureContext', { value, configurable: true });

beforeEach(() => setSecureContext(true));
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('sign-in when the browser will not keep the session cookie', () => {
  it('explains it instead of bouncing back to an empty login screen', async () => {
    setSecureContext(false);
    stubServer(401);
    mount();
    const alert = await screen.findByRole('alert');
    expect(alert.textContent).toMatch(/won’t keep the session on a plain http address/);
    expect(alert.querySelector('a')?.getAttribute('href')).toContain('papyra.app/docs/troubleshooting');
    expect(screen.queryByText('notes home')).toBeNull();
  });

  it('goes straight in when the session was kept', async () => {
    setSecureContext(false);
    stubServer(200);
    mount();
    await waitFor(() => expect(screen.getByText('notes home')).toBeTruthy());
    expect(screen.queryByRole('alert')).toBeNull();
  });

  it('does not ask on a secure address', async () => {
    const calls = stubServer(401);
    mount();
    await waitFor(() => expect(screen.getByText('notes home')).toBeTruthy());
    expect(calls.some(url => url.includes('/api/auth/me'))).toBe(false);
  });
});
