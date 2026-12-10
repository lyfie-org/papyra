// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { ToastProvider } from './ToastProvider';
import DueLens from './DueLens';
import type { Note } from '../types/note';

const note = (over: Partial<Note> & Pick<Note, 'id' | 'title'>): Note => ({
  tags: [], color: null, pinned: false, archived: false, kind: 'todo', trashed: false,
  updated: '2026-11-01T00:00:00Z', body: '', ...over,
});

const TODAY = '2026-11-20';
const puts: { url: string; body: { body: string } }[] = [];

beforeEach(() => {
  puts.length = 0;
  vi.stubGlobal('navigator', { ...globalThis.navigator, onLine: true });
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    if (String(url).startsWith('/api/todos/due')) return new Response(JSON.stringify({ today: TODAY }), { status: 200 });
    if (init?.method === 'PUT') {
      puts.push({ url: String(url), body: JSON.parse(String(init.body)) });
      return new Response(JSON.stringify({ id: 'x' }), { status: 200 });
    }
    return new Response('{}', { status: 200 });
  }));
});
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

function show(notes: Note[]) {
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  queryClient.setQueryData(['todos', 'today'], { today: TODAY });
  render(
    <QueryClientProvider client={queryClient}>
      <MemoryRouter><ToastProvider><DueLens notes={notes} /></ToastProvider></MemoryRouter>
    </QueryClientProvider>,
  );
}

const NOTES = [
  note({ id: 'bills', title: 'Bills', body: '- [ ] rent 📅 2026-11-18\n- [ ] phone 📅 2026-11-20 ⏰ 09:00\n- [ ] insurance 📅 2026-11-25\n- [ ] taxes 📅 2027-01-15\n- [ ] undated\n- [x] done thing 📅 2026-11-20' }),
  note({ id: 'chores', title: 'Chores', body: '- [ ] bins 📅 2026-11-20' }),
  note({ id: 'locked', title: 'Locked', secure: true, body: '- [ ] secret 📅 2026-11-20' }),
  note({ id: 'shelved', title: 'Shelved', archived: true, body: '- [ ] shelved 📅 2026-11-20' }),
  note({ id: 'binned', title: 'Binned', trashed: true, body: '- [ ] binned 📅 2026-11-20' }),
  note({ id: 'plain', title: 'Plain note', kind: 'note', body: '- [ ] in a note 📅 2026-11-20' }),
];

describe('DueLens', () => {
  it('groups open dated items into Overdue, Today, Next 7 days and Later, soonest first', async () => {
    show(NOTES);
    const headings = await screen.findAllByRole('heading', { level: 2 });
    expect(headings.map((h) => h.textContent?.replace(/\d+$/, '').trim())).toEqual(['Overdue', 'Today', 'Next 7 days', 'Later']);
    const today = screen.getByRole('region', { name: /^Today/ });
    expect(within(today).getAllByRole('checkbox').map((c) => c.getAttribute('aria-labelledby'))).toHaveLength(2);
    expect(within(today).getByText('phone')).toBeTruthy();
    expect(within(today).getByText('bins')).toBeTruthy();
  });

  it('leaves out ticked, undated, locked, archived, trashed and plain-note items', () => {
    show(NOTES);
    for (const text of ['done thing', 'undated', 'secret', 'shelved', 'binned', 'in a note']) expect(screen.queryByText(text)).toBeNull();
  });

  it('shows where each item lives and links to the list', () => {
    show(NOTES);
    expect(screen.getByRole('link', { name: 'Chores' }).getAttribute('href')).toBe('/note/chores');
  });

  it('ticks an item in place, rewriting only its mark, and keeps it visible struck through', async () => {
    show(NOTES);
    const row = screen.getByText('bins').closest('li') as HTMLElement;
    fireEvent.click(within(row).getByRole('checkbox'));
    await waitFor(() => expect(puts).toHaveLength(1));
    expect(puts[0].url).toBe('/api/notes/chores');
    expect(puts[0].body.body).toBe('- [x] bins 📅 2026-11-20');
    expect(screen.getByText('bins').closest('li')?.className).toContain('is-done');
  });

  it('changes a due date through the chip and writes the line back with the new token', async () => {
    show(NOTES);
    fireEvent.click(screen.getByRole('button', { name: /^Overdue, was due Nov 18\./ }));
    fireEvent.click(screen.getByRole('button', { name: 'Tomorrow' }));
    await waitFor(() => expect(puts).toHaveLength(1));
    expect(puts[0].url).toBe('/api/notes/bills');
    expect(puts[0].body.body.split('\n')[0]).toBe('- [ ] rent 📅 2026-11-21');
    expect(puts[0].body.body.split('\n')[1]).toBe('- [ ] phone 📅 2026-11-20 ⏰ 09:00');
  });

  it('says what to do when nothing has a date', () => {
    show([note({ id: 'a', title: 'A', body: '- [ ] nothing dated' })]);
    expect(screen.getByRole('heading', { name: 'Nothing has a due date yet' })).toBeTruthy();
  });
});
