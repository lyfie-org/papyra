// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import SharePage from './SharePage';
import { putNote } from '../lib/notesApi';

vi.mock('../lib/notesApi', () => ({ putNote: vi.fn(async () => 'saved') }));

const calls: { url: string; method: string; body: Record<string, unknown> }[] = [];
let answer: () => Response = () => new Response(JSON.stringify({ id: 'n1', created: true }), { status: 200 });

beforeEach(() => {
  calls.length = 0;
  answer = () => new Response(JSON.stringify({ id: 'n1', created: true }), { status: 200 });
  vi.mocked(putNote).mockClear();
  vi.stubGlobal('fetch', vi.fn(async (url: string, init: RequestInit) => {
    calls.push({ url: String(url), method: String(init?.method), body: JSON.parse(String(init?.body)) });
    return answer();
  }));
});
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

function show(query: Record<string, string>) {
  render(
    <QueryClientProvider client={new QueryClient()}>
      <MemoryRouter initialEntries={[`/share?${new URLSearchParams(query)}`]}><SharePage /></MemoryRouter>
    </QueryClientProvider>,
  );
}

const save = () => fireEvent.click(screen.getByRole('button', { name: 'Save' }));

describe('SharePage', () => {
  it('saves nothing until you say so', () => {
    show({ url: 'https://a.example/x', title: 'A story' });
    expect((screen.getByLabelText('Title') as HTMLInputElement).value).toBe('A story');
    expect(screen.getByText('https://a.example/x')).toBeTruthy();
    expect(calls).toHaveLength(0);
  });

  it('clips a shared link, asking the server to read it', async () => {
    show({ text: 'https://a.example/x', title: 'A story' });
    fireEvent.change(screen.getByLabelText('Tags, separated by commas'), { target: { value: 'later, #read' } });
    save();
    await waitFor(() => expect(screen.getByRole('status').textContent).toBe('Saved.'));
    expect(calls).toEqual([{ url: '/api/clip', method: 'POST', body: { url: 'https://a.example/x', title: 'A story', tags: ['later', 'read'], fetch: true } }]);
    expect(screen.getByRole('link', { name: 'Open it' }).getAttribute('href')).toBe('/note/n1');
  });

  it('can keep just the link', async () => {
    show({ url: 'https://a.example/x' });
    fireEvent.click(screen.getByLabelText('Save the article’s text, not just the link'));
    save();
    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].body.fetch).toBe(false);
  });

  it('saves highlighted words as a quote and does not read the page', async () => {
    show({ text: '"Rain is likely." https://a.example/x' });
    expect(screen.queryByRole('checkbox')).toBeNull();
    save();
    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].body).toMatchObject({ selection: 'Rain is likely.', fetch: false });
  });

  it('turns shared words with no link into an ordinary note in the Inbox', async () => {
    show({ title: 'Idea', text: 'Plant the beans' });
    fireEvent.change(screen.getByLabelText('Your note'), { target: { value: 'soon' } });
    save();
    await waitFor(() => expect(screen.getByRole('status').textContent).toBe('Saved.'));
    expect(calls).toHaveLength(0);
    expect(vi.mocked(putNote).mock.calls[0][1]).toMatchObject({ title: 'Idea', body: 'soon\n\nPlant the beans', tags: ['Inbox'], kind: 'note' });
  });

  it('says when it was saved before', async () => {
    answer = () => new Response(JSON.stringify({ id: 'n1', created: false }), { status: 200 });
    show({ url: 'https://a.example/x' });
    save();
    await waitFor(() => expect(screen.getByRole('status').textContent).toBe('You saved this before.'));
  });

  it('keeps what you typed when saving fails', async () => {
    answer = () => new Response(JSON.stringify({ error: 'No room.' }), { status: 422 });
    show({ url: 'https://a.example/x' });
    fireEvent.change(screen.getByLabelText('Your note'), { target: { value: 'keep me' } });
    save();
    await waitFor(() => expect(screen.getByRole('alert').textContent).toBe('No room.'));
    expect((screen.getByLabelText('Your note') as HTMLTextAreaElement).value).toBe('keep me');
  });

  it('explains itself when nothing was shared', () => {
    show({});
    expect(screen.getByText(/Nothing was shared/)).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Save' })).toBeNull();
  });
});
