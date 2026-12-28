import { pickVoiceFormat, toWav } from './journalVoice';

export const PAUSE_MS = 800;
export const MIN_MS = 1200;
export const MAX_MS = 20_000;
export const IDLE_MS = 8000;
const TICK_MS = 100;
const QUIETEST_SPEECH = 0.008;

export type Cut = 'send' | 'drop' | null;

export function nextCut({ heard, quietMs, lengthMs }: { heard: boolean; quietMs: number; lengthMs: number }): Cut {
  if (heard && lengthMs >= MIN_MS && quietMs >= PAUSE_MS) return 'send';
  if (lengthMs >= MAX_MS) return heard ? 'send' : 'drop';
  if (!heard && lengthMs >= IDLE_MS) return 'drop';
  return null;
}

export async function writeOut(wav: Blob): Promise<string> {
  const res = await fetch('/api/transcription/dictate', {
    method: 'POST',
    headers: { 'Content-Type': 'audio/wav' },
    body: wav,
  });
  if (!res.ok) throw new Error(`dictation failed: ${res.status}`);
  return ((await res.json()) as { text: string }).text;
}

export interface DictationEvents {
  onText: (text: string) => void;
  onLevel: (level: number) => void;
  onPending: (count: number) => void;
  onFailed: () => void;
}

export interface Dictation {
  stop: () => Promise<void>;
  cancel: () => void;
}

export async function startDictation(
  events: DictationEvents,
  send: (wav: Blob) => Promise<string> = async (part) => writeOut(await toWav(part)),
): Promise<Dictation> {
  const format = pickVoiceFormat((m) => MediaRecorder.isTypeSupported(m));
  if (!format) throw new DOMException('This browser can’t record audio.', 'NotSupportedError');
  const media = await navigator.mediaDevices.getUserMedia({ audio: true });
  const context = new AudioContext();
  void context.resume();
  const analyser = context.createAnalyser();
  analyser.fftSize = 1024;
  context.createMediaStreamSource(media).connect(analyser);
  const samples = new Float32Array(analyser.fftSize);

  let cancelled = false;
  let queue = Promise.resolve();
  let pending = 0;
  let noise = 0.004;
  let heard = false;
  let quietMs = 0;
  let startedAt = Date.now();

  const record = () => {
    const chunks: Blob[] = [];
    const recorder = new MediaRecorder(media, { mimeType: format.mime });
    recorder.ondataavailable = (e) => { if (e.data.size > 0) chunks.push(e.data); };
    recorder.start();
    return { recorder, chunks };
  };
  let current = record();

  const finish = (part: typeof current, keep: boolean) => {
    const done = new Promise<void>((resolve) => { part.recorder.onstop = () => resolve(); });
    part.recorder.stop();
    if (!keep) return;
    events.onPending(++pending);
    queue = queue.then(async () => {
      await done;
      try {
        if (cancelled) return;
        const text = await send(new Blob(part.chunks, { type: format.mime }));
        if (text && !cancelled) events.onText(text);
      } catch {
        if (!cancelled) events.onFailed();
      } finally {
        events.onPending(--pending);
      }
    });
  };

  const restart = (keep: boolean) => {
    const old = current;
    current = record();
    finish(old, keep);
    heard = false;
    quietMs = 0;
    startedAt = Date.now();
  };

  const timer = setInterval(() => {
    analyser.getFloatTimeDomainData(samples);
    let sum = 0;
    for (const s of samples) sum += s * s;
    const level = Math.sqrt(sum / samples.length);
    noise = level < noise ? level : noise * 0.995 + level * 0.005;
    const speaking = level > Math.max(QUIETEST_SPEECH, noise * 3);
    events.onLevel(level);
    if (speaking) { heard = true; quietMs = 0; } else quietMs += TICK_MS;
    const cut = nextCut({ heard, quietMs, lengthMs: Date.now() - startedAt });
    if (cut) restart(cut === 'send');
  }, TICK_MS);

  let closed = false;
  const close = (keep: boolean) => {
    if (closed) return;
    closed = true;
    clearInterval(timer);
    finish(current, keep && heard);
    media.getTracks().forEach((t) => t.stop());
    void context.close();
  };

  return {
    stop: async () => { close(true); await queue; },
    cancel: () => { cancelled = true; close(false); },
  };
}
