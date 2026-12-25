import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { refreshMediaLimits } from '../lib/mediaLimits';
import { send } from './useChannels';

export type SpeechError = 'network' | 'refused' | 'checksum' | 'disk_space' | 'load_failed' | 'missing_file';

export type SpeechEngine = 'off' | 'local' | 'external';

export interface Transcription {
  engine: SpeechEngine;
  host: string | null;
  mine: { writeOut: boolean; addAutomatically: boolean };
  usage: { usedMinutes: number; capMinutes: number } | null;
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

export interface SpeechAdmin {
  engine: SpeechEngine;
  url: string;
  hasKey: boolean;
  externalAvailable: boolean;
  model: string;
  metered: boolean;
  capMinutes: number;
}

export interface SpeechAdminWrite {
  engine?: SpeechEngine;
  url?: string;
  key?: string;
  model?: string;
  metered?: boolean;
  capMinutes?: number;
  allowHost?: boolean;
}

export const SPEECH_ADMIN_KEY = ['transcription-admin'] as const;

export function useSpeechAdmin() {
  return useQuery({ queryKey: SPEECH_ADMIN_KEY, queryFn: () => send<SpeechAdmin>('GET', '/api/admin/transcription') });
}

export function useSaveSpeechAdmin() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (body: SpeechAdminWrite) => send<null>('PUT', '/api/admin/transcription', body),
    onSuccess: () => {
      void refreshMediaLimits();
      return Promise.all([qc.invalidateQueries({ queryKey: SPEECH_ADMIN_KEY }), qc.invalidateQueries({ queryKey: TRANSCRIPTION_KEY })]);
    },
  });
}

export function useTestSpeechAdmin() {
  return useMutation({
    mutationFn: (body: SpeechAdminWrite) => send<{ ok: boolean; code?: string }>('POST', '/api/admin/transcription/test', body),
  });
}

export const useSaveMySpeech = () => useSpeechAction(
  (body: { writeOut?: boolean; addAutomatically?: boolean; host?: string }) => send<null>('PUT', '/api/transcription/me', body));

