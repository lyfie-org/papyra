import { useCallback, useState } from 'react';

export type Voice =
  | { kind: 'record'; upload?: (file: File) => Promise<void> }
  | { kind: 'dictate' };

export function useVoice() {
  const [voice, setVoice] = useState<Voice | null>(null);
  const record = useCallback((upload?: (file: File) => Promise<void>) => setVoice({ kind: 'record', upload }), []);
  const dictate = useCallback(() => setVoice({ kind: 'dictate' }), []);
  const close = useCallback(() => setVoice(null), []);
  return { voice, record, dictate, close };
}
