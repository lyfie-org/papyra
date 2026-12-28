// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import ConnectClipperPage from './ConnectClipperPage';
import { clearResume, pendingResume, rememberForSignIn } from '../lib/resumeAfterSignIn';

const CHALLENGE = 'abc123'.padEnd(64, '0');

afterEach(() => { cleanup(); vi.unstubAllGlobals(); clearResume(); });

function show(search = `?challenge=${CHALLENGE}&name=Clipper%20(Chrome)`) {
  render(
    <QueryClientProvider client={new QueryClient()}>
      <MemoryRouter initialEntries={[`/connect-clipper${search}`]}><ConnectClipperPage /></MemoryRouter>
    </QueryClientProvider>,
  );
}

describe('ConnectClipperPage', () => {
  it('says who is asking, what they may do, and the code to compare', () => {
    show();
    expect(screen.getByText(/Clipper \(Chrome\)/)).toBeTruthy();
    expect(screen.getByText(/can’t read, change or delete/)).toBeTruthy();
    expect(screen.getByText('ABC-123')).toBeTruthy();
    expect((screen.getByRole('button', { name: 'Allow' }) as HTMLButtonElement).disabled).toBe(true);
  });

  it('sends the challenge with your code and then says you can close the tab', async () => {
    const fetch = vi.fn<(url: string, init: RequestInit) => Promise<Response>>(async () => new Response('{}', { status: 200 }));
    vi.stubGlobal('fetch', fetch);
    show();
    fireEvent.change(screen.getByLabelText('Code from your authenticator app'), { target: { value: '123456' } });
    fireEvent.click(screen.getByRole('button', { name: 'Allow' }));

    await waitFor(() => expect(screen.getByRole('status').textContent).toContain('close this tab'));
    expect(fetch.mock.calls[0][0]).toBe('/api/keys/pair');
    expect(JSON.parse(String(fetch.mock.calls[0][1].body))).toEqual({ challenge: CHALLENGE, name: 'Clipper (Chrome)', code: '123456' });
  });

  it('shows why the server said no and lets you try again', async () => {
    vi.stubGlobal('fetch', async () => new Response(JSON.stringify({ error: 'That code didn’t match.' }), { status: 401 }));
    show();
    fireEvent.change(screen.getByLabelText('Code from your authenticator app'), { target: { value: '000000' } });
    fireEvent.click(screen.getByRole('button', { name: 'Allow' }));
    await waitFor(() => expect(screen.getByRole('alert').textContent).toBe('That code didn’t match.'));
    expect(screen.getByRole('button', { name: 'Allow' })).toBeTruthy();
  });

  it('refuses a link that is missing its half', () => {
    show('?name=Clipper');
    expect(screen.getByText(/isn’t complete/)).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Allow' })).toBeNull();
  });
});

describe('coming back after signing in', () => {
  it('remembers the connect page only', () => {
    rememberForSignIn('/settings', '?tab=data');
    expect(pendingResume()).toBeNull();
    rememberForSignIn('/connect-clipper', '?challenge=x');
    expect(pendingResume()).toBe('/connect-clipper?challenge=x');
    clearResume();
    expect(pendingResume()).toBeNull();
  });

  it('remembers something you shared while signed out', () => {
    rememberForSignIn('/share', '?url=https%3A%2F%2Fa.example');
    expect(pendingResume()).toBe('/share?url=https%3A%2F%2Fa.example');
  });

  it('never resumes to somewhere else, whatever is stored', () => {
    sessionStorage.setItem('papyra.resume', 'https://evil.example/');
    expect(pendingResume()).toBeNull();
  });
});
