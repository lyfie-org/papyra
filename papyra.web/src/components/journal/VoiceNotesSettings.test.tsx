// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import VoiceNotesSettings from './VoiceNotesSettings';
import type { Transcription } from '../../hooks/useTranscription';

let journalOn = true;
vi.mock('../../hooks/useJournal', () => ({ useJournalEnabled: () => journalOn }));

const json = (body: unknown) => new Response(JSON.stringify(body), { headers: { 'Content-Type': 'application/json' } });

const base: Transcription = {
  engine: 'local', host: null, mine: { writeOut: true, addAutomatically: false }, usage: null,
  state: 'ready', model: 'tiny.en', active: 'tiny.en', done: 0, total: 0, error: null, managedByConfig: false, canManage: false, models: [],
};

let current: Transcription;
let puts: unknown[];

function mount() {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(<MemoryRouter><QueryClientProvider client={client}><VoiceNotesSettings /></QueryClientProvider></MemoryRouter>);
}

beforeEach(() => {
  current = { ...base };
  puts = [];
  journalOn = true;
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    if (url === '/api/media/limits') return json({});
    if (init?.method === 'PUT') {
      const body = JSON.parse(init.body as string);
      puts.push(body);
      current = { ...current, mine: { ...current.mine, ...body } };
      return new Response(null, { status: 204 });
    }
    return json(current);
  }));
});
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('VoiceNotesSettings', () => {
  it('with the server’s own engine, is on by default and can be turned off', async () => {
    mount();
    const write = await screen.findByRole('switch', { name: /Write out my voice notes/ }) as HTMLInputElement;
    expect(write.checked).toBe(true);
    expect(screen.getByText('Recordings and transcripts never leave your server.')).toBeTruthy();
    expect(screen.queryByRole('link')).toBeNull();
    fireEvent.click(screen.getByRole('switch', { name: 'Add the words to my journal day automatically' }));
    await waitFor(() => expect(puts).toEqual([{ addAutomatically: true }]));
    fireEvent.click(write);
    await waitFor(() => expect(puts[1]).toEqual({ writeOut: false }));
  });

  it('with an external service, names where recordings go and sends that name when you agree', async () => {
    current = { ...base, engine: 'external', host: 'api.openai.com', state: 'off', mine: { writeOut: false, addAutomatically: false }, usage: { usedMinutes: 12, capMinutes: 60 } };
    mount();
    const write = await screen.findByRole('switch', { name: /Write out my voice notes/ }) as HTMLInputElement;
    expect(write.checked).toBe(false);
    expect(screen.getByText('Recordings are sent to api.openai.com to be written out.')).toBeTruthy();
    expect(screen.getByText('12 of 60 minutes used this month.')).toBeTruthy();
    expect(screen.queryByRole('switch', { name: /journal day/ })).toBeNull();
    fireEvent.click(write);
    await waitFor(() => expect(puts).toEqual([{ writeOut: true, host: 'api.openai.com' }]));
  });

  it('offers no switch when nothing can write them out, and points administrators at the setting', async () => {
    current = { ...base, engine: 'off', canManage: true };
    mount();
    expect(await screen.findByText('Voice notes aren’t written out on this server.')).toBeTruthy();
    expect(screen.queryByRole('switch')).toBeNull();
    expect(screen.getByRole('link', { name: 'Set up in Administration → Voice notes' }).getAttribute('href')).toBe('/settings?tab=voice');
    cleanup();
    current = { ...base, state: 'off' };
    journalOn = false;
    mount();
    expect(await screen.findByText('Voice notes aren’t set up on this server yet.')).toBeTruthy();
  });
});
