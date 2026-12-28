import { useCallback } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import type { Note } from '../types/note';
import { putNote } from '../lib/notesApi';

export function useTodoWrite() {
  const queryClient = useQueryClient();
  return useCallback(async (note: Note, body: string) => {
    await putNote(note.id, {
      title: note.title, tags: note.tags, color: note.color,
      pinned: note.pinned, archived: note.archived, kind: 'todo', body,
    }, note.updated);
    void queryClient.invalidateQueries({ queryKey: ['notes'] });
  }, [queryClient]);
}
