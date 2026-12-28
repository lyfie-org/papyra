import { extractMediaRefs } from './mediaRefs';

const IMAGE = /\.(?:jpe?g|png|gif|webp|avif|heic|heif|bmp|tiff?)$/i;

/** The pictures a day's text shows, in the order they appear, each once. */
export function dayImages(markdown: string | null | undefined): string[] {
  return extractMediaRefs(markdown).filter((name) => IMAGE.test(name));
}

/** A small, cached picture for the strip: the server resizes, the original is never fetched. */
export function stripThumb(name: string, width = 160): string {
  return `/api/media/${encodeURIComponent(name)}/thumb?w=${width}`;
}
