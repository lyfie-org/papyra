import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { refreshMediaLimits } from '../lib/mediaLimits';
import { send } from './useChannels';

export type SpeechError = 'network' | 'refused' | 'checksum' | 'disk_space' | 'load_failed' | 'missing_file';

export interface Transcription {
  state: 'off' | 'checking' | 'downloading' | 'ready' | 'error';
  model: string | null;
  active: string | null;
  done: number;
  total: number;
  error: SpeechError | null;
  managedByConfig: boolean;
  canManage: boolean;
  models: { id: string; bytes: number }[];
}

export const TRANSCRIPTION_KEY = ['transcription'] as const;
export const speechPolling = { ms: 1500 };

const busy = (state: Transcription['state'] | undefined) => state === 'downloading' || state === 'checking';

export function useTranscription(enabled = true) {
  return useQuery({
    queryKey: TRANSCRIPTION_KEY,
    queryFn: () => send<Transcription>('GET', '/api/transcription'),
    enabled,
    refetchInterval: query => (busy(query.state.data?.state) ? speechPolling.ms : false),
  });
}

function useSpeechAction<T>(run: (value: T) => Promise<unknown>) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: run,
    onSettled: () => {
      void refreshMediaLimits();
      return qc.invalidateQueries({ queryKey: TRANSCRIPTION_KEY });
    },
  });
}

export const useStartSpeechDownload = () =>
  useSpeechAction((model: string) => send<null>('POST', '/api/transcription/download', { model }));

export const useCancelSpeechDownload = () =>
  useSpeechAction(() => send<null>('DELETE', '/api/transcription/download'));

export const useRemoveSpeechModel = () =>
  useSpeechAction(() => send<null>('DELETE', '/api/transcription'));
