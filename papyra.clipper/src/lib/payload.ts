import { countImages, countWords, stripImages } from './format.ts'
import { MAX_MARKDOWN } from './markdown.ts'
import type { Extraction, Kind } from './types.ts'
import type { ClipPayload } from './server.ts'

export type Mode = 'article' | 'selection' | 'bookmark'

export interface Choices {
  pictures: boolean
  replies: boolean
  whole: boolean
}

export interface Fields extends Choices {
  title: string
  tags: string
  collection: string
  note: string
}

export function defaultMode(page: Extraction): Mode {
  if (page.selection) return 'selection'
  return page.articleShaped && (page.markdown || page.replies) ? 'article' : 'bookmark'
}

export function splitTags(text: string): string[] {
  return [...new Set(text.split(',').map((t) => t.trim().replace(/^#/, '')).filter(Boolean))]
}

export function contentFor(page: Extraction, mode: Mode, choices: Choices): string {
  if (mode === 'bookmark') return ''
  let text = mode === 'selection'
    ? page.selection ?? ''
    : [choices.whole && page.whole ? page.whole : page.markdown, choices.replies && !choices.whole ? page.replies : null]
        .filter(Boolean)
        .join('\n\n')
  if (!choices.pictures) text = stripImages(text)
  return text.slice(0, MAX_MARKDOWN)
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
  const content = contentFor(page, mode, fields)
  if (mode === 'selection' && content) payload.selection = content
  if (mode === 'article' && content) {
    payload.markdown = content
    payload.saveImages = fields.pictures && countImages(content) > 0
  }
  return payload
}

const NAMES: Record<Kind, string> = {
  article: 'Article',
  chat: 'Chat',
  post: 'Post',
  document: 'Document',
  video: 'Video',
  page: 'Page',
  link: 'Link',
}

export function contentName(page: Extraction): string {
  return NAMES[page.kind === 'link' ? 'article' : page.kind]
}

const many = (n: number, word: string) => `${n.toLocaleString('en-US')} ${word}${n === 1 ? '' : 's'}`

export function summaryOf(page: Extraction, mode: Mode, choices: Choices): string {
  if (mode === 'bookmark') return `${page.source} · link and title only`
  const content = contentFor(page, mode, choices)
  const parts = [mode === 'selection' ? 'Your selection' : page.source]
  if (mode === 'article' && page.messages) parts.push(many(page.messages, 'message'))
  if (mode === 'article' && choices.replies && !choices.whole && page.repliesShown) {
    const label = page.repliesLabel.replace(/s$/, '')
    parts.push(page.repliesTotal > page.repliesShown ? `${page.repliesShown} of ${many(page.repliesTotal, label)}` : many(page.repliesShown, label))
  }
  parts.push(many(countWords(content), 'word'))
  const pictures = countImages(content)
  if (pictures) parts.push(many(pictures, 'picture'))
  return parts.join(' · ')
}

export function noticeFor(page: Extraction, mode: Mode, choices: Choices): string {
  if (page.notice === 'canvas') return 'This page draws its content in a way no clipper can read, so only the link is saved. Select text first to save a quote.'
  if (mode !== 'article') return ''
  if (page.kind === 'post' && choices.replies && page.repliesShown === 0 && page.repliesTotal > 0) {
    return `The ${page.repliesLabel} haven’t loaded yet. Scroll down to them, then open the clipper again.`
  }
  if (page.kind === 'post' && choices.replies && page.repliesTotal > page.repliesShown) {
    return `Only the ${page.repliesLabel} loaded on the page are saved. Scroll further to get more.`
  }
  if (page.kind === 'page') return 'There’s no single article here, so the whole page is saved.'
  return ''
}

export function isClippable(url: string | undefined): url is string {
  return !!url && /^https?:\/\//i.test(url)
}
