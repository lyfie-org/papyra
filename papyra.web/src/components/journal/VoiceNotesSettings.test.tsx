// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import VoiceNotesSettings from './VoiceNotesSettings';
import { speechPolling, type Transcription } from '../../hooks/useTranscription';

const json = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

const base: Transcription = {
  state: 'off', model: null, active: null, done: 0, total: 0, error: null, managedByConfig: false, canManage: true,
  models: [{ id: 'base.en', bytes: 147_964_211 }, { id: 'tiny.en', bytes: 77_704_715 }],
};

let current: Transcription;
let calls: { url: string; method: string; body?: unknown }[];
let replies: Record<string, () => Response>;

function mount() {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(<QueryClientProvider client={client}><VoiceNotesSettings /></QueryClientProvider>);
}

beforeEach(() => {
  current = { ...base };
  calls = [];
  replies = {};
  speechPolling.ms = 20;
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    const method = init?.method ?? 'GET';
    const body = init?.body ? JSON.parse(init.body as string) : undefined;
    calls.push({ url, method, body });
    if (replies[`${method} ${url}`]) return replies[`${method} ${url}`]();
    if (url === '/api/media/limits') return json({ transcription: false });
    if (method === 'GET') return json(current);
    if (method === 'POST') current = { ...current, state: 'downloading', model: body.model, done: 0, total: 100 };
    if (method === 'DELETE') current = { ...base };
    return new Response(null, { status: 204 });
  }));
});
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('VoiceNotesSettings', () => {
  it('downloads the chosen model, shows how far it is, and can be stopped', async () => {
    mount();
    expect(await screen.findByText('Not set up')).toBeTruthy();
    expect(screen.getByText('Recordings and transcripts never leave your server.')).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: 'Set up' }));
    const select = screen.getByLabelText('Model') as HTMLSelectElement;
    expect(Array.from(select.options).map(o => o.textContent)).toEqual(
      ['English, standard (148 MB)', 'English, fast (78 MB), for small computers']);
    fireEvent.change(select, { target: { value: 'tiny.en' } });
    fireEvent.click(screen.getByRole('button', { name: 'Download' }));

    expect(await screen.findByText('Downloading… 0%')).toBeTruthy();
    expect(calls.find(c => c.method === 'POST')?.body).toEqual({ model: 'tiny.en' });
    current = { ...current, done: 45 };
    expect(await screen.findByText('Downloading… 45%')).toBeTruthy();
    expect((screen.getByRole('progressbar') as HTMLProgressElement).value).toBe(45);

    fireEvent.click(screen.getByRole('button', { name: 'Cancel download' }));
    expect(await screen.findByText('Not set up')).toBeTruthy();
    expect(calls.some(c => c.method === 'DELETE' && c.url === '/api/transcription/download')).toBe(true);
    expect(calls.some(c => c.url === '/api/media/limits')).toBe(true);
  });

  it('when on, names the model and can remove it', async () => {
    current = { ...base, state: 'ready', model: 'base.en', active: 'base.en' };
    mount();
    expect(await screen.findByText('On, using English, standard (148 MB)')).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: 'Change' }));
    expect((screen.getByRole('button', { name: 'Download' }) as HTMLButtonElement).disabled).toBe(true);
    fireEvent.click(screen.getByRole('button', { name: 'Remove model' }));
    await waitFor(() => expect(calls.some(c => c.method === 'DELETE' && c.url === '/api/transcription')).toBe(true));
    expect(await screen.findByText('Not set up')).toBeTruthy();
  });

  it('shows a member the state without any way to change it', async () => {
    current = { ...base, canManage: false };
    mount();
    expect(await screen.findByText('Ask an administrator to set this up.')).toBeTruthy();
    expect(screen.queryByRole('button')).toBeNull();
  });

  it('leaves a model set by configuration alone', async () => {
    current = { ...base, state: 'ready', managedByConfig: true };
    mount();
    expect(await screen.findByText('On, using the model set in your server’s configuration')).toBeTruthy();
    expect(screen.queryByRole('button')).toBeNull();
  });

  it.each([
    ['disk_space', 'There isn’t enough free space on the server.'],
    ['network', /Set up again to carry on where it stopped/],
  ] as const)('says why it failed: %s', async (error, words) => {
    current = { ...base, state: 'error', error };
    mount();
    expect(await screen.findByText(words)).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Set up' })).toBeTruthy();
  });

  it('shows the server’s refusal', async () => {
    replies['POST /api/transcription/download'] = () => json({ error: 'A speech model is already being set up.' }, 409);
    mount();
    fireEvent.click(await screen.findByRole('button', { name: 'Set up' }));
    fireEvent.click(screen.getByRole('button', { name: 'Download' }));
    expect((await screen.findByRole('alert')).textContent).toBe('A speech model is already being set up.');
  });
});
