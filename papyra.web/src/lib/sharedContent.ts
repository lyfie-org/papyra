export interface Shared {
  url: string | null;
  title: string;
  text: string;
}

const LINK = /https?:\/\/[^\s<>"']+/gi;
const MAX_TEXT = 190_000;

function isWeb(value: string): boolean {
  return /^https?:\/\/[^\s]+$/i.test(value);
}

function unquote(value: string): string {
  return value.replace(/^["“”]+|["“”]+$/g, '').trim();
}

export function readShared(params: URLSearchParams): Shared {
  const title = (params.get('title') ?? '').trim();
  const given = (params.get('url') ?? '').trim();
  let text = (params.get('text') ?? '').trim().slice(0, MAX_TEXT);
  let url: string | null = isWeb(given) ? given : null;
  if (!url) {
    const found = text.match(LINK);
    if (found) url = found[found.length - 1].replace(/[.,;:!?)\]]+$/, '');
  }
  if (!url && isWeb(title)) url = title;
  if (url) text = unquote(text.split(url).join('').trim());
  const name = title === url ? '' : title;
  return { url, title: name, text: text === name ? '' : text };
}
