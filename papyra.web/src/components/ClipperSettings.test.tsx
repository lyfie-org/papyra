// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { ToastProvider } from './ToastProvider';
import ClipperSettings from './ClipperSettings';

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

function show(keys: { id: number; name: string; scope: string }[], clip = { id: 'n1', created: true }) {
  const sent: unknown[] = [];
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    if (url === '/api/keys') return new Response(JSON.stringify(keys), { status: 200 });
    sent.push(JSON.parse(String(init?.body)));
    return new Response(JSON.stringify(clip), { status: 200 });
  }));
  render(
    <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
      <MemoryRouter><ToastProvider><ClipperSettings /></ToastProvider></MemoryRouter>
    </QueryClientProvider>,
  );
  return sent;
}

describe('ClipperSettings', () => {
  it('gives the download and the address to type', async () => {
    show([]);
    expect(screen.getByRole('link', { name: 'Download' }).getAttribute('href')).toContain('/releases/latest');
    expect(screen.getByText(location.origin)).toBeTruthy();
    await waitFor(() => expect(screen.getByText('No clipper is connected yet.')).toBeTruthy());
  });

  it('names the connected clippers and no other keys', async () => {
    show([{ id: 1, name: 'Web clipper (Chrome)', scope: 'capture' }, { id: 2, name: 'backup script', scope: 'notes' }]);
    await waitFor(() => expect(screen.getByText('Web clipper (Chrome)')).toBeTruthy());
    expect(screen.queryByText(/backup script/)).toBeNull();
  });

  it('saves a test bookmark that reads nothing from anywhere', async () => {
    const sent = show([]);
    fireEvent.click(screen.getByRole('button', { name: 'Save one' }));
    await waitFor(() => expect(screen.getByRole('link', { name: 'Open it' })).toBeTruthy());
    expect(sent).toHaveLength(1);
    expect(sent[0]).not.toHaveProperty('fetch');
    expect(screen.getByRole('link', { name: 'Open it' }).getAttribute('href')).toBe('/note/n1');
  });
});
