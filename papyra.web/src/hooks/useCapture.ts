import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { CAPTURE_KEY, send, type ChatChannel } from './useChannels';

export type CaptureTarget = 'inbox' | 'journal' | 'todo';
export type CapturePlace = 'inbox' | 'todo' | 'journal' | 'note' | 'clip';

export interface Captured {
  id: string;
  at: string;
  where: CapturePlace;
  noteId: string | null;
  day: string | null;
  undone: boolean;
  canUndo: boolean;
}

export interface CaptureChannel {
  channel: ChatChannel;
  serverOn: boolean;
  linked: boolean;
  accept: boolean;
  target: CaptureTarget;
  todoNoteId: string | null;
  sendTo: string | null;
  problem: 'needs_direct' | 'topic_unsuitable' | 'refused' | 'unreachable' | null;
  recent: Captured[];
}

export const capturePolling = { ms: 8000 };

export function useCapture() {
  return useQuery({
    queryKey: CAPTURE_KEY,
    queryFn: () => send<{ channels: CaptureChannel[] }>('GET', '/api/capture'),
    refetchInterval: query => (query.state.data?.channels.some(c => c.accept) ? capturePolling.ms : false),
  });
}

export function useSaveCapture(channel: ChatChannel) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (patch: { accept?: boolean; target?: CaptureTarget; todoNoteId?: string }) =>
      send<null>('PUT', `/api/capture/${channel}`, patch),
    onSettled: () => qc.invalidateQueries({ queryKey: CAPTURE_KEY }),
  });
}

export function useUndoCapture() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (id: string) => send<{ ok: boolean; message: string }>('POST', `/api/capture/${id}/undo`),
    onSettled: () => Promise.all([
      qc.invalidateQueries({ queryKey: CAPTURE_KEY }),
      qc.invalidateQueries({ queryKey: ['notes'] }),
    ]),
  });
}
