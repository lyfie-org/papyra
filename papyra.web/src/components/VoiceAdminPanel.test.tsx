// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import VoiceAdminPanel from './VoiceAdminPanel';
import { speechPolling, type SpeechAdmin, type Transcription } from '../hooks/useTranscription';

const json = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

const base: Transcription = {
  engine: 'local', host: null, mine: { writeOut: true, addAutomatically: false }, usage: null,
  state: 'off', model: null, active: null, done: 0, total: 0, error: null, managedByConfig: false, canManage: true,
  models: [{ id: 'base.en', bytes: 147_964_211 }, { id: 'tiny.en', bytes: 77_704_715 }],
};
const blank: SpeechAdmin = { engine: 'local', url: '', hasKey: false, model: '', metered: false, capMinutes: 0, externalAvailable: false };

let current: Transcription;
let admin: SpeechAdmin;
let calls: { url: string; method: string; body?: Record<string, unknown> }[];
let replies: Record<string, () => Response>;

function mount() {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(<QueryClientProvider client={client}><VoiceAdminPanel /></QueryClientProvider>);
}

const sent = (method: string, url: string) => calls.filter(c => c.method === method && c.url === url).map(c => c.body);
const type = (label: string, value: string) => fireEvent.change(screen.getByLabelText(label), { target: { value } });

beforeEach(() => {
  current = { ...base };
  admin = { ...blank };
  calls = [];
  replies = {};
  speechPolling.ms = 20;
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    const method = init?.method ?? 'GET';
    const body = init?.body ? JSON.parse(init.body as string) : undefined;
    calls.push({ url, method, body });
    if (replies[`${method} ${url}`]) return replies[`${method} ${url}`]();
    if (url === '/api/media/limits') return json({ transcription: false });
    if (url === '/api/admin/transcription' && method === 'GET') return json(admin);
    if (url === '/api/admin/transcription/test') return json({ ok: false, code: 'key' });
    if (url === '/api/admin/transcription') { admin = { ...admin, ...body, hasKey: admin.hasKey || !!body.key }; return new Response(null, { status: 204 }); }
    if (method === 'GET') return json(current);
    if (method === 'POST') current = { ...current, state: 'downloading', model: body.model, done: 0, total: 100 };
    if (method === 'DELETE') current = { ...base };
    return new Response(null, { status: 204 });
  }));
});
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('VoiceAdminPanel, on this server', () => {
  it('downloads the chosen model, shows how far it is, and can be stopped', async () => {
    mount();
    expect(await screen.findByText('Off')).toBeTruthy();
    expect(screen.getByText('What you say never leaves your server.')).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: 'Turn on' }));
    const select = screen.getByLabelText('Which languages do you speak?') as HTMLSelectElement;
    expect(Array.from(select.options).map(o => o.textContent)).toEqual(
      ['English (148 MB), recommended', 'English, for a small computer (78 MB)']);
    fireEvent.change(select, { target: { value: 'tiny.en' } });
    fireEvent.click(screen.getByRole('button', { name: 'Download and turn on' }));

    expect(await screen.findByText('Downloading… 0%')).toBeTruthy();
    current = { ...current, done: 45 };
    expect(await screen.findByText('Downloading… 45%')).toBeTruthy();
    expect((screen.getByRole('progressbar') as HTMLProgressElement).value).toBe(45);
    fireEvent.click(screen.getByRole('button', { name: 'Cancel download' }));
    expect(await screen.findByText('Off')).toBeTruthy();
    expect(sent('DELETE', '/api/transcription/download')).toHaveLength(1);
  });

  it('when on, names the model and can remove it', async () => {
    current = { ...base, state: 'ready', model: 'base.en', active: 'base.en' };
    mount();
    expect(await screen.findByText('On · English (148 MB), recommended')).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: 'Change' }));
    expect((screen.getByRole('button', { name: 'Download and turn on' }) as HTMLButtonElement).disabled).toBe(true);
    fireEvent.click(screen.getByRole('button', { name: 'Turn off and delete' }));
    expect(await screen.findByText('Off')).toBeTruthy();
  });

  it('leaves a model set by configuration alone, and says why a download failed', async () => {
    current = { ...base, state: 'ready', managedByConfig: true };
    mount();
    expect(await screen.findByText('On, using the model set in your server’s configuration')).toBeTruthy();
    expect(screen.queryByRole('button')).toBeNull();
    cleanup();
    current = { ...base, state: 'error', error: 'disk_space' };
    mount();
    expect(await screen.findByText('There isn’t enough free space on the server.')).toBeTruthy();
  });

  it('offers no other service, and turns back on where it was switched off', async () => {
    admin = { ...blank, engine: 'off' };
    current = { ...base, state: 'ready', model: 'base.en', active: 'base.en' };
    mount();
    expect(await screen.findByText('Off')).toBeTruthy();
    expect(screen.queryByRole('radio')).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: 'Turn on' }));
    fireEvent.click(screen.getAllByRole('button', { name: 'Turn on' }).at(-1)!);
    await waitFor(() => expect(sent('PUT', '/api/admin/transcription')).toEqual([{ engine: 'local' }]));
    expect(sent('POST', '/api/transcription/download')).toHaveLength(0);
  });
});

describe('VoiceAdminPanel, external service', () => {
  beforeEach(() => { admin = { ...blank, externalAvailable: true }; });

  it('can be switched off', async () => {
    mount();
    fireEvent.click(await screen.findByRole('radio', { name: 'Off' }));
    await waitFor(() => expect(sent('PUT', '/api/admin/transcription')).toEqual([{ engine: 'off' }]));
  });

  it('switches over only once the service is filled in, with a cap only if it charges', async () => {
    mount();
    fireEvent.click(await screen.findByRole('radio', { name: 'An external service' }));
    expect(sent('PUT', '/api/admin/transcription')).toHaveLength(0);
    expect((screen.getByRole('button', { name: 'Save' }) as HTMLButtonElement).disabled).toBe(true);
    expect(screen.queryByLabelText('Minutes per person each month')).toBeNull();

    type('Address', 'https://api.openai.com/v1');
    type('API key', 'sk-abc');
    type('Model', 'whisper-1');
    fireEvent.click(screen.getByRole('switch', { name: 'This service charges by the minute' }));
    type('Minutes per person each month', '60');
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(sent('PUT', '/api/admin/transcription')).toEqual([
      { engine: 'external', url: 'https://api.openai.com/v1', model: 'whisper-1', key: 'sk-abc', metered: true, capMinutes: 60 },
    ]));
    expect(await screen.findByText('whisper-1 at https://api.openai.com/v1')).toBeTruthy();
  });

  it('keeps the saved key unless a new one is typed, and reports the test', async () => {
    admin = { ...blank, engine: 'external', url: 'https://x.test/v1', hasKey: true, model: 'm', externalAvailable: true };
    mount();
    fireEvent.click(await screen.findByRole('button', { name: 'Change' }));
    expect((screen.getByLabelText('API key') as HTMLInputElement).placeholder).toBe('Leave empty to keep the saved key');
    fireEvent.click(screen.getByRole('button', { name: /Test with a 2-second clip/ }));
    expect(await screen.findByText('The service refused the API key.')).toBeTruthy();
    expect(sent('POST', '/api/admin/transcription/test')).toEqual([{ url: 'https://x.test/v1', model: 'm' }]);
  });

  it('offers to allow a service on your own network', async () => {
    let tries = 0;
    replies['PUT /api/admin/transcription'] = () => (tries++ === 0
      ? json({ code: 'needs_https', host: 'whisper.lan', error: 'Use an https address.' }, 400)
      : new Response(null, { status: 204 }));
    mount();
    fireEvent.click(await screen.findByRole('radio', { name: 'An external service' }));
    type('Address', 'http://whisper.lan/v1');
    type('Model', 'm');
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    fireEvent.click(await screen.findByRole('button', { name: 'Allow whisper.lan and save' }));
    await waitFor(() => expect(sent('PUT', '/api/admin/transcription')[1]).toMatchObject({ allowHost: true }));
  });
});
