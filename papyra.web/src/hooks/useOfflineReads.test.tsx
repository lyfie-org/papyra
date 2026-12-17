// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, renderHook, waitFor } from '@testing-library/react';
import { onlineManager, QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ReactNode } from 'react';

vi.mock('../lib/notesApi', () => ({ fetchNotesMerged: vi.fn(async () => []) }));
vi.mock('../lib/journalApi', async (original) => ({
  ...(await original<typeof import('../lib/journalApi')>()),
  fetchToday: vi.fn(async () => ({ entry: {} })),
  fetchEntry: vi.fn(async () => ({ entry: { date: '2026-01-01', body: '', tags: [] }, etag: null })),
}));

import { fetchNotesMerged } from '../lib/notesApi';
import { fetchEntry, fetchToday } from '../lib/journalApi';
import { useNotes } from './useNotes';
import { useJournalToday } from './useJournal';
import { useJournalSession } from './useJournalSession';

function wrapper({ children }: { children: ReactNode }) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  return <QueryClientProvider client={client}>{children}</QueryClientProvider>;
}

beforeEach(() => { vi.clearAllMocks(); onlineManager.setOnline(false); });
afterEach(() => { cleanup(); onlineManager.setOnline(true); });

describe('reads that have an offline copy still run with no network', () => {
  it('notes', async () => {
    renderHook(() => useNotes(), { wrapper });
    await waitFor(() => expect(fetchNotesMerged).toHaveBeenCalled());
  });

  it('the journal’s today page', async () => {
    renderHook(() => useJournalToday(), { wrapper });
    await waitFor(() => expect(fetchToday).toHaveBeenCalled());
  });

  it('a journal day', async () => {
    renderHook(() => useJournalSession('2026-01-01'), { wrapper });
    await waitFor(() => expect(fetchEntry).toHaveBeenCalled());
  });
});
