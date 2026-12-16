// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { LexicalEditor } from 'lexical';
import VoiceTranscripts from './VoiceTranscripts';
import { ownRecording, textPolling } from '../lib/voiceText';

const json = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

let root: HTMLDivElement;
let states: Record<string, string | null>;
let calls: { url: string; method: string }[];

const editor = {
  registerRootListener(listener: (el: HTMLElement | null) => void) {
    listener(root);
    return () => {};
  },
} as unknown as LexicalEditor;

function card(src: string) {
  const figure = document.createElement('div');
  figure.className = 'luthor-media';
  figure.setAttribute('data-luthor-media-kind', 'audio');
  figure.innerHTML = `<audio src="${src}"></audio>`;
  root.appendChild(figure);
  return figure;
}

function mount(onAdd?: (name: string, text: string) => boolean) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  return render(<QueryClientProvider client={client}><VoiceTranscripts editor={editor} onAdd={onAdd} /></QueryClientProvider>);
}

beforeEach(() => {
  textPolling.pendingMs = 20;
  textPolling.newMs = 20;
  root = document.createElement('div');
  document.body.appendChild(root);
  states = {};
  calls = [];
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    const method = init?.method ?? 'GET';
    calls.push({ url, method });
    const name = decodeURIComponent(url.split('/')[3]);
    if (url.endsWith('/meta')) return json({ text: states[name] ?? null });
    if (url.endsWith('/text')) return json({ kind: 'transcript', text: 'ask not what your country can do for you' });
    if (url.endsWith('/transcribe')) { states[name] = 'pending'; return new Response(null, { status: 202 }); }
    return json({}, 404);
  }));
});
afterEach(() => { cleanup(); root.remove(); vi.unstubAllGlobals(); });

describe('ownRecording', () => {
  it('takes only your own recordings', () => {
    expect(ownRecording('/api/media/voice%20note.wav?v=2')).toBe('voice note.wav');
    expect(ownRecording('https://x.test/papyra/api/media/a.WAV')).toBe('a.WAV');
    expect(ownRecording('/api/media/a.weba')).toBe('a.weba');
    expect(ownRecording('/api/media/a.mp4')).toBeNull();
    expect(ownRecording('/api/shared/tok/media/a.wav')).toBeNull();
    expect(ownRecording('/api/shares/incoming/3/media/a.wav')).toBeNull();
    expect(ownRecording(null)).toBeNull();
  });
});

describe('VoiceTranscripts', () => {
  it('says it is working, then offers the words, which can be copied or added', async () => {
    const figure = card('/api/media/a.wav');
    states['a.wav'] = 'pending';
    const added = vi.fn(() => true);
    const written = vi.fn(async () => {});
    vi.stubGlobal('navigator', { clipboard: { writeText: written } });
    mount(added);

    expect(await screen.findByText('Transcribing…')).toBeTruthy();
    expect(figure.querySelector('.voice-chip-host')?.getAttribute('contenteditable')).toBe('false');
    states['a.wav'] = 'transcript';
    const open = await screen.findByRole('button', { name: 'Transcript' });

    fireEvent.click(open);
    const panel = within(screen.getByRole('dialog', { name: 'Transcript' }));
    expect(await panel.findByText('ask not what your country can do for you')).toBeTruthy();
    fireEvent.click(panel.getByRole('button', { name: 'Copy' }));
    expect(written).toHaveBeenCalledWith('ask not what your country can do for you');
    expect(await panel.findByRole('button', { name: 'Copied' })).toBeTruthy();
    fireEvent.click(panel.getByRole('button', { name: 'Add to the day' }));
    expect(added).toHaveBeenCalledWith('a.wav', 'ask not what your country can do for you');
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(document.activeElement).toBe(open);
  });

  it('closes on Escape, keeps Tab inside, and offers no Add outside the journal', async () => {
    card('/api/media/a.wav');
    states['a.wav'] = 'transcript';
    mount();
    const open = await screen.findByRole('button', { name: 'Transcript' });
    fireEvent.click(open);
    const dialog = screen.getByRole('dialog');
    await within(dialog).findByText(/ask not/);
    expect(within(dialog).queryByRole('button', { name: 'Add to the day' })).toBeNull();

    const close = within(dialog).getByRole('button', { name: 'Close' });
    close.focus();
    fireEvent.keyDown(close, { key: 'Tab' });
    expect(document.activeElement).toBe(within(dialog).getByRole('button', { name: 'Copy' }));
    fireEvent.keyDown(dialog, { key: 'Escape' });
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(document.activeElement).toBe(open);
  });

  it('keeps its keys and clicks away from the editor around it', async () => {
    card('/api/media/a.wav');
    states['a.wav'] = 'transcript';
    const editorHeard = vi.fn();
    ['keydown', 'keyup', 'click'].forEach(type => root.addEventListener(type, editorHeard));
    mount();
    const open = await screen.findByRole('button', { name: 'Transcript' });
    fireEvent.keyDown(open, { key: 'Enter' });
    fireEvent.keyUp(open, { key: 'Enter' });
    fireEvent.click(open);
    expect(editorHeard).not.toHaveBeenCalled();
    expect(screen.getByRole('dialog', { name: 'Transcript' })).toBeTruthy();
  });

  it('lets a failed one be tried again', async () => {
    card('/api/media/b.wav');
    states['b.wav'] = 'failed';
    mount();
    expect(await screen.findByText('Couldn’t transcribe')).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: 'Try again' }));
    expect(await screen.findByText('Transcribing…')).toBeTruthy();
    expect(calls.some(c => c.method === 'POST' && c.url === '/api/media/b.wav/text/transcribe')).toBe(true);
  });

  it('offers to write out an older recording, and says when the month’s minutes are used up', async () => {
    card('/api/media/old.weba');
    card('/api/media/big.wav');
    states['old.weba'] = 'available';
    states['big.wav'] = 'limit';
    mount();
    expect(await screen.findByText('Monthly limit reached')).toBeTruthy();
    fireEvent.click(await screen.findByRole('button', { name: 'Write out' }));
    expect(await screen.findByText('Transcribing…')).toBeTruthy();
    expect(calls.some(c => c.method === 'POST' && c.url === '/api/media/old.weba/text/transcribe')).toBe(true);
  });

  it('looks again a few times for a new recording, then stops; leaves other audio alone', async () => {
    card('/api/media/new.wav');
    card('/api/media/clip.mp4');
    card('/api/shared/tok/media/c.wav');
    mount();
    await waitFor(() => expect(calls.length).toBeGreaterThanOrEqual(6));
    await new Promise((r) => setTimeout(r, 150));
    expect(calls).toHaveLength(6);
    expect(calls.every(c => c.url === '/api/media/new.wav/meta')).toBe(true);
    expect(screen.queryByRole('button')).toBeNull();
  });
});
