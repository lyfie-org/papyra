export const MEDIA_TEXT_KEY = ['media-text'] as const;
export const textPolling = { pendingMs: 5000, newMs: 3000 };

const AUDIO = /\.(?:wav|weba|webm|m4a|mp3|ogg|opus|flac)$/i;
const OWN = /\/api\/media\/([^/?#]+)(?:[?#]|$)/;

export function ownRecording(src: string | null | undefined): string | null {
  const match = src ? OWN.exec(src) : null;
  if (!match) return null;
  const name = decodeURIComponent(match[1]);
  return AUDIO.test(name) ? name : null;
}
