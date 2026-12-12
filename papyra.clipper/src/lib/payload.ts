import type { Extraction } from './extract.ts'
import type { ClipPayload } from './server.ts'

export type Mode = 'article' | 'selection' | 'bookmark'

export interface Fields {
  title: string
  tags: string
  collection: string
  note: string
  saveImages: boolean
}

export function defaultMode(page: Extraction): Mode {
  if (page.selection) return 'selection'
  return page.articleShaped && page.markdown ? 'article' : 'bookmark'
}

export function splitTags(text: string): string[] {
  return [...new Set(text.split(',').map((t) => t.trim().replace(/^#/, '')).filter(Boolean))]
}

export function payloadFor(page: Extraction, mode: Mode, fields: Fields): ClipPayload {
  const payload: ClipPayload = { url: page.url }
  const title = fields.title.trim()
  const note = fields.note.trim()
  const collection = fields.collection.trim()
  const tags = splitTags(fields.tags)
  if (title) payload.title = title
  if (note) payload.note = note
  if (collection) payload.collection = collection
  if (tags.length > 0) payload.tags = tags
  if (mode === 'selection' && page.selection) payload.selection = page.selection
  if (mode === 'article' && page.markdown) {
    payload.markdown = page.markdown
    payload.saveImages = fields.saveImages
  }
  return payload
}

export function isClippable(url: string | undefined): url is string {
  return !!url && /^https?:\/\//i.test(url)
}
