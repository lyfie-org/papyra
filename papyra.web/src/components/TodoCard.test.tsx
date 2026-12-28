// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { Note } from '../types/note';
import { removeLine, restoreLine } from '../lib/checklist';
import { setAskBeforeRemoving } from '../hooks/useAskBeforeRemoving';
import { ConfirmProvider } from './ConfirmProvider';
import { ToastProvider } from './ToastProvider';
import TodoCard from './TodoCard';

const put = vi.hoisted(() => vi.fn());
vi.mock('../lib/notesApi', () => ({ putNote: put }));
vi.mock('../hooks/useTodoToday', () => ({ useTodoToday: () => '2026-11-20' }));

const BODY = '- [ ] one\n- [ ] two 📅 2026-11-20 ⏰ 14:30\n- [ ] three';
const note: Note = {
  id: 'n', title: 'List', body: BODY, tags: [], color: null, pinned: false, archived: false,
  trashed: false, secure: false, kind: 'todo', updated: '2026-11-20T00:00:00Z',
} as Note;

function mount() {
  const client = new QueryClient();
  client.setQueryData(['notes'], [note]);
  put.mockImplementation(async (_id: string, payload: { body: string }) => {
    client.setQueryData(['notes'], [{ ...note, body: payload.body }]);
    return 'saved';
  });
  render(
    <QueryClientProvider client={client}>
      <MemoryRouter>
        <ToastProvider><ConfirmProvider><TodoCard note={note} /></ConfirmProvider></ToastProvider>
      </MemoryRouter>
    </QueryClientProvider>,
  );
}

const lastBody = () => (put.mock.calls.at(-1)![1] as { body: string }).body;
const remove = () => fireEvent.click(screen.getByRole('button', { name: 'Remove “two”' }));

afterEach(cleanup);
beforeEach(() => {
  put.mockReset();
  localStorage.clear();
  setAskBeforeRemoving(true);
});

describe('removing a to-do item', () => {
  it('asks first, and Cancel keeps the item', async () => {
    mount();
    remove();
    expect(screen.getByRole('alertdialog').textContent).toContain('two');
    expect(document.activeElement?.textContent).toBe('Cancel');
    fireEvent.click(screen.getByRole('button', { name: 'Cancel' }));
    await waitFor(() => expect(screen.queryByRole('alertdialog')).toBeNull());
    expect(put).not.toHaveBeenCalled();
  });

  it('removes on confirm, and Undo puts it back where it was', async () => {
    mount();
    remove();
    fireEvent.click(screen.getByRole('button', { name: 'Remove' }));
    await waitFor(() => expect(lastBody()).toBe('- [ ] one\n- [ ] three'));
    fireEvent.click(await screen.findByRole('button', { name: 'Undo' }));
    await waitFor(() => expect(lastBody()).toBe(BODY));
  });

  it('stops asking once "Don’t ask me again" is ticked, and still offers Undo', async () => {
    mount();
    remove();
    fireEvent.click(screen.getByRole('checkbox', { name: 'Don’t ask me again' }));
    fireEvent.click(screen.getByRole('button', { name: 'Remove' }));
    await waitFor(() => expect(put).toHaveBeenCalledTimes(1));
    fireEvent.click(await screen.findByRole('button', { name: 'Undo' }));
    await waitFor(() => expect(put).toHaveBeenCalledTimes(2));
    remove();
    expect(screen.queryByRole('alertdialog')).toBeNull();
    await waitFor(() => expect(put).toHaveBeenCalledTimes(3));
  });

  it('does not remember the tick when the person cancels', async () => {
    mount();
    remove();
    fireEvent.click(screen.getByRole('checkbox', { name: 'Don’t ask me again' }));
    fireEvent.click(screen.getByRole('button', { name: 'Cancel' }));
    remove();
    expect(screen.getByRole('alertdialog')).toBeTruthy();
  });

  it('shows the exact day and time on the due chip', () => {
    mount();
    const chip = screen.getByRole('button', { name: /Change the due date of two/ });
    expect(chip.getAttribute('data-tooltip')).toMatch(/2026.*14:30$/);
    expect(chip.getAttribute('data-tooltip')).not.toMatch(/Today|two/);
  });
});

describe('removeLine and restoreLine', () => {
  it.each([0, 1, 2])('round-trips line %i', (line) => {
    const raw = BODY.split('\n')[line];
    const result = removeLine(BODY, line, raw)!;
    expect(restoreLine(result.body, result.removed)).toBe(BODY);
  });

  it('round-trips the only line', () => {
    const result = removeLine('- [ ] one', 0, '- [ ] one')!;
    expect(result.body).toBe('');
    expect(restoreLine(result.body, result.removed)).toBe('- [ ] one');
  });

  it('finds the item again when the list moved on in between', () => {
    const result = removeLine(BODY, 1, BODY.split('\n')[1])!;
    expect(restoreLine(`- [ ] new\n${result.body}`, result.removed)).toBe(`- [ ] new\n${BODY}`);
  });

  it('does nothing when the line is already gone', () => {
    expect(removeLine(BODY, 1, '- [ ] gone')).toBeNull();
  });
});
