import { Readability } from '@mozilla/readability'
import type TurndownService from 'turndown'
import { cleanDocument, plainLength, strip, wholeOf } from './clean.ts'
import { MAX_MARKDOWN, MAX_SELECTION, converter, tidy, toMarkdown } from './markdown.ts'
import { SITES } from './sites/index.ts'
import type { Extraction, SiteResult } from './types.ts'

export type { Extraction, Kind } from './types.ts'

const MIN_ARTICLE_TEXT = 400
const FRAGMENT_RATIO = 0.4
const FRAGMENT_MIN = 1500

function selectionOf(doc: Document, selection: Selection | null, td: TurndownService): string | null {
  if (!selection || selection.isCollapsed || selection.rangeCount === 0) return null
  const holder = doc.createElement('div')
  for (let i = 0; i < selection.rangeCount; i++) holder.append(selection.getRangeAt(i).cloneContents())
  const text = toMarkdown(strip(holder), td) || selection.toString().trim()
  return text ? text.slice(0, MAX_SELECTION) : null
}

interface Read {
  title: string
  markdown: string | null
  whole: string | null
  shaped: boolean
  fragment: boolean
}

function generic(doc: Document, td: TurndownService): Read {
  const clean = cleanDocument(doc)
  const wholeElement = wholeOf(clean)
  const wholeLength = plainLength(wholeElement)
  const whole = toMarkdown(wholeElement, td) || null
  const parsed = attempt(() => new Readability(clean, { keepClasses: true }).parse())
  if (!parsed?.content) return { title: '', markdown: null, whole, shaped: false, fragment: false }
  const holder = doc.implementation.createHTMLDocument('')
  holder.body.innerHTML = parsed.content
  const markdown = tidy(td.turndown(holder.body.innerHTML))
  const length = plainLength(holder.body)
  const linked = Array.from(holder.querySelectorAll('a')).reduce((n, a) => n + (a.textContent ?? '').trim().length, 0)
  const shaped = length >= MIN_ARTICLE_TEXT && linked / length < 0.5 && holder.querySelector('table table') === null
  const fragment = wholeLength >= FRAGMENT_MIN && length < wholeLength * FRAGMENT_RATIO
  return { title: parsed.title ?? '', markdown: markdown || null, whole, shaped, fragment }
}

function attempt<T>(work: () => T): T | null {
  try {
    return work()
  } catch {
    return null
  }
}

async function fromSite(doc: Document, url: URL): Promise<SiteResult | null> {
  const site = SITES.find((s) => s.matches(url))
  if (!site) return null
  try {
    return await site.read(doc, url)
  } catch {
    return null
  }
}

const capped = (text: string | null | undefined) => (text ? text.slice(0, MAX_MARKDOWN) : null)

const plain = (text: string) => text.toLowerCase().replace(/[^\p{L}\p{N}]+/gu, '')

function untitled(markdown: string | null | undefined, title: string): string | null {
  if (!markdown) return null
  const heading = /^#{1,2} +(.*)(\n+|$)/.exec(markdown)
  return heading && plain(heading[1]) === plain(title) ? markdown.slice(heading[0].length) || null : markdown
}

export async function extractPage(doc: Document, selection: Selection | null): Promise<Extraction> {
  const address = doc.location?.href ?? doc.URL
  const url = new URL(address)
  const td = converter()
  const quoted = selectionOf(doc, selection, td)
  const base: Extraction = {
    url: address,
    title: doc.title.trim(),
    kind: 'article',
    source: url.hostname.replace(/^www\./, ''),
    markdown: null,
    whole: null,
    selection: quoted,
    replies: null,
    repliesLabel: 'comments',
    repliesShown: 0,
    repliesTotal: 0,
    messages: 0,
    notice: null,
    articleShaped: false,
  }

  const site = await fromSite(doc, url)
  if (site && (site.markdown || site.replies || site.notice === 'canvas')) {
    const title = (site.title || base.title).trim()
    return {
      ...base,
      ...site,
      title,
      markdown: capped(untitled(site.markdown, title)),
      replies: capped(site.replies),
      articleShaped: !!site.markdown,
    }
  }

  const read = attempt(() => generic(doc, td))
  if (!read) return base
  const useWhole = read.fragment && !!read.whole
  const title = (read.title || base.title).trim()
  const markdown = untitled(useWhole ? read.whole : read.markdown, title)
  const whole = untitled(read.whole, title)
  return {
    ...base,
    title,
    kind: useWhole ? 'page' : 'article',
    markdown: capped(markdown),
    whole: useWhole || whole === markdown ? null : capped(whole),
    articleShaped: useWhole || read.shaped,
  }
}
