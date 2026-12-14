// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import CaptureSection from './CaptureSection';
import type { CaptureChannel } from '../hooks/useCapture';

vi.mock('../hooks/useNotes', () => ({
  useNotes: () => ({
    data: [
      { id: 'chores', title: 'Chores', kind: 'todo', trashed: false, secure: false, archived: false },
      { id: 'secret', title: 'Secret list', kind: 'todo', trashed: false, secure: true, archived: false },
      { id: 'gone', title: 'Binned list', kind: 'todo', trashed: true, secure: false, archived: false },
      { id: 'essay', title: 'Essay', kind: 'note', trashed: false, secure: false, archived: false },
    ],
  }),
}));
let journalOn = true;
vi.mock('../hooks/useJournal', () => ({ useJournalEnabled: () => journalOn }));

const json = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

const entry = (over: Partial<CaptureChannel> = {}): CaptureChannel => ({
  channel: 'telegram', serverOn: true, linked: true, accept: false, target: 'inbox', todoNoteId: null, sendTo: null,
  problem: null, recent: [], ...over,
});

let current: CaptureChannel;
let calls: { url: string; method: string; body?: unknown }[];
let replies: Record<string, () => Response>;

function mount(channel: CaptureChannel['channel'] = current.channel) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(
    <MemoryRouter>
      <QueryClientProvider client={client}><CaptureSection channel={channel} /></QueryClientProvider>
    </MemoryRouter>,
  );
}

const accept = () => screen.getByRole('switch', { name: 'Accept messages' }) as HTMLInputElement;
const options = (label: string) => Array.from((screen.getByLabelText(label) as HTMLSelectElement).options).map(o => o.textContent);

beforeEach(() => {
  current = entry();
  calls = [];
  replies = {};
  journalOn = true;
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    const method = init?.method ?? 'GET';
    const body = init?.body ? JSON.parse(init.body as string) : undefined;
    calls.push({ url, method, body });
    if (replies[`${method} ${url}`]) return replies[`${method} ${url}`]();
    if (method === 'GET' && url === '/api/capture') return json({ channels: [current] });
    if (method === 'PUT') { current = { ...current, ...body }; return new Response(null, { status: 204 }); }
    return json({}, 404);
  }));
});
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('CaptureSection', () => {
  it('starts switched off, with nothing else to set until it is on', async () => {
    mount();
    expect(await screen.findByRole('heading', { name: 'Add to Papyra from Telegram' })).toBeTruthy();
    expect(accept().checked).toBe(false);
    expect(screen.queryByRole('combobox')).toBeNull();
    expect(screen.queryByText('What you can send')).toBeNull();

    fireEvent.click(accept());
    await waitFor(() => expect(screen.getByText('What you can send')).toBeTruthy());
    expect(calls.find(c => c.method === 'PUT')).toEqual({ url: '/api/capture/telegram', method: 'PUT', body: { accept: true } });
    expect(screen.getByText('Send a message to your Papyra bot in Telegram.')).toBeTruthy();
    expect(document.querySelectorAll('.capture__help dt')).toHaveLength(6);
  });

  it('saves where plain messages go, and which list, offering only lists that can be written to', async () => {
    current = entry({ accept: true });
    mount();
    await screen.findByLabelText('Plain messages go to');
    expect(options('Plain messages go to')).toEqual(['The Chat inbox note', 'Today’s journal', 'A to-do list']);
    expect(options('To-do list')).toEqual(['Chat to-dos, made when first needed', 'Chores']);

    fireEvent.change(screen.getByLabelText('Plain messages go to'), { target: { value: 'todo' } });
    await waitFor(() => expect(calls.some(c => c.method === 'PUT' && JSON.stringify(c.body) === '{"target":"todo"}')).toBe(true));
    fireEvent.change(screen.getByLabelText('To-do list'), { target: { value: 'chores' } });
    await waitFor(() => expect(calls.some(c => c.method === 'PUT' && JSON.stringify(c.body) === '{"todoNoteId":"chores"}')).toBe(true));
  });

  it('still shows a chosen list that has since been locked', async () => {
    current = entry({ accept: true, todoNoteId: 'secret' });
    mount();
    const select = await screen.findByLabelText('To-do list') as HTMLSelectElement;
    expect(select.value).toBe('secret');
  });

  it('leaves the journal out when it is switched off', async () => {
    journalOn = false;
    current = entry({ accept: true });
    mount();
    await screen.findByLabelText('Plain messages go to');
    expect(options('Plain messages go to')).toEqual(['The Chat inbox note', 'A to-do list']);
  });

  it('shows the ntfy inbox topic, and not the server address around it', async () => {
    current = entry({ channel: 'ntfy', accept: true, sendTo: 'https://ntfy.sh/papyra-abc-in' });
    mount();
    expect(await screen.findByText('papyra-abc-in')).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Copy topic' })).toBeTruthy();
  });

  it('names the Discord bot, and warns that Discord keeps nothing for later', async () => {
    current = entry({ channel: 'discord', accept: true, sendTo: 'PapyraBot', problem: 'refused' });
    mount();
    expect(await screen.findByText(/Send a direct message to PapyraBot in Discord\./)).toBeTruthy();
    expect(screen.getByText(/while your server is off are not picked up/)).toBeTruthy();
    expect(screen.getByText('Discord refused the bot’s token. Ask an administrator.')).toBeTruthy();
  });

  it.each([
    [entry({ channel: 'discord', linked: false, problem: 'needs_direct' }), /A channel webhook can only send/],
    [entry({ linked: false }), /Turn “Send notifications here” on/],
  ])('explains why there is no switch', async (state, words) => {
    current = state;
    mount();
    expect(await screen.findByText(words)).toBeTruthy();
    expect(screen.queryByRole('switch')).toBeNull();
  });

  it('will not switch ntfy on with a topic that is easy to guess', async () => {
    current = entry({ channel: 'ntfy', problem: 'topic_unsuitable' });
    mount();
    expect(await screen.findByText(/needs 12 to 61 characters/)).toBeTruthy();
    expect(accept().disabled).toBe(true);
  });

  it('shows the server’s reason when it refuses', async () => {
    replies['PUT /api/capture/telegram'] = () => json({ code: 'not_linked', error: 'Connect this notification service first.' }, 409);
    mount();
    await screen.findByRole('switch');
    fireEvent.click(accept());
    expect(await screen.findByRole('alert')).toBeTruthy();
    expect(screen.getByRole('alert').textContent).toBe('Connect this notification service first.');
    expect(accept().checked).toBe(false);
  });

  it('lists what arrived, links to it, and undoes only what still can be', async () => {
    const at = new Date().toISOString();
    current = entry({
      recent: [
        { id: 'a1', at, where: 'inbox', noteId: 'Chat inbox', day: null, undone: false, canUndo: true },
        { id: 'b2', at, where: 'journal', noteId: null, day: '2026-12-10', undone: false, canUndo: false },
        { id: 'c3', at, where: 'note', noteId: 'idea', day: null, undone: true, canUndo: false },
      ],
    });
    replies['POST /api/capture/a1/undo'] = () => json({ ok: false, message: 'It changed since, so I left it as it is.' });
    mount();
    await screen.findByText('Recent captures');
    expect(screen.getByRole('link', { name: 'Chat inbox' }).getAttribute('href')).toBe('/note/Chat%20inbox');
    expect(screen.getByRole('link', { name: 'Journal' }).getAttribute('href')).toBe('/journal/2026-12-10');
    expect(screen.queryByRole('link', { name: 'New note' })).toBeNull();
    expect(screen.getByText('Undone')).toBeTruthy();

    const buttons = screen.getAllByRole('button');
    expect(buttons).toHaveLength(1);
    expect(buttons[0].getAttribute('aria-label')).toMatch(/^Undo what was added to Chat inbox /);
    fireEvent.click(buttons[0]);
    expect(await screen.findByText('It changed since, so I left it as it is.')).toBeTruthy();
  });

  it('is absent when the administrator has not switched the service on', async () => {
    current = entry({ serverOn: false });
    mount();
    await waitFor(() => expect(calls).toHaveLength(1));
    expect(screen.queryByRole('heading')).toBeNull();
  });
});
