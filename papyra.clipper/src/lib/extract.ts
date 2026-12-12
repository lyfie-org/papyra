import { Readability } from '@mozilla/readability'
import TurndownService from 'turndown'
import { strikethrough, taskListItems } from 'turndown-plugin-gfm'

export interface Extraction {
  url: string
  title: string
  markdown: string | null
  selection: string | null
  articleShaped: boolean
}

export const MAX_MARKDOWN = 1_900_000
export const MAX_SELECTION = 190_000
const MIN_ARTICLE_TEXT = 400

function converter(): TurndownService {
  const td = new TurndownService({ headingStyle: 'atx', codeBlockStyle: 'fenced', bulletListMarker: '-', emDelimiter: '_' })
  td.use([strikethrough, taskListItems])
  td.remove(['script', 'style', 'noscript', 'iframe', 'form', 'button'])
  td.addRule('barePre', {
    filter: (node) => node.nodeName === 'PRE' && !node.querySelector('code'),
    replacement: (_content, node) => {
      const element = node as unknown as Element
      const language = /(?:^|\s)(?:language|lang)-([\w+-]+)/.exec(element.className)?.[1] ?? ''
      const text = (element.textContent ?? '').replace(/\n$/, '')
      const fence = text.includes('```') ? '~~~' : '```'
      return `\n\n${fence}${language}\n${text}\n${fence}\n\n`
    },
  })
  td.addRule('inlineData', {
    filter: (node) => node.nodeName === 'IMG' && (node.getAttribute('src') ?? '').startsWith('data:'),
    replacement: () => '',
  })
  td.addRule('table', {
    filter: 'table',
    replacement: (_content, node) => `\n\n${table(node as unknown as HTMLTableElement, td)}\n\n`,
  })
  return td
}

function cellsOf(row: Element): Element[] {
  return Array.from(row.children).filter((c) => c.nodeName === 'TD' || c.nodeName === 'TH')
}

function rowsOf(element: Element): Element[] {
  return Array.from(element.querySelectorAll('tr')).filter((row) => row.closest('table') === element)
}

function isLayout(element: Element, rows: Element[]): boolean {
  if (element.querySelector('table')) return true
  if (rows.every((r) => cellsOf(r).length < 2)) return true
  return rows.some((r) => cellsOf(r).some((c) => c.querySelector('pre, ul, ol, h1, h2, h3, blockquote') !== null || c.querySelectorAll('p').length > 1))
}

function table(element: HTMLTableElement, td: TurndownService): string {
  const rows = rowsOf(element)
  if (rows.length === 0) return ''
  if (isLayout(element, rows)) {
    return rows
      .flatMap((r) => cellsOf(r).map((c) => td.turndown(c.innerHTML).trim()))
      .filter(Boolean)
      .join('\n\n')
  }
  const grid = rows.map((r) =>
    cellsOf(r).map((c) => td.turndown(c.innerHTML).replace(/\s*\n\s*/g, ' ').replace(/(?<!\\)\|/g, '\\|').trim()),
  )
  const width = Math.max(...grid.map((r) => r.length))
  const line = (cells: string[]) => `| ${Array.from({ length: width }, (_, i) => cells[i] ?? '').join(' | ')} |`
  const caption = element.querySelector('caption')?.textContent?.trim()
  const body = [line(grid[0]), line(Array<string>(width).fill('---')), ...grid.slice(1).map(line)].join('\n')
  return caption ? `${caption}\n\n${body}` : body
}

function tidy(markdown: string): string {
  return markdown.replace(/[ \t]+\n/g, '\n').replace(/\n{3,}/g, '\n\n').trim()
}

function selectionOf(doc: Document, selection: Selection | null, td: TurndownService): string | null {
  if (!selection || selection.isCollapsed || selection.rangeCount === 0) return null
  const holder = doc.createElement('div')
  for (let i = 0; i < selection.rangeCount; i++) holder.append(selection.getRangeAt(i).cloneContents())
  const text = tidy(td.turndown(holder.innerHTML)) || selection.toString().trim()
  return text ? text.slice(0, MAX_SELECTION) : null
}

function article(doc: Document, td: TurndownService): { title: string; markdown: string; shaped: boolean } | null {
  const parsed = new Readability(doc.cloneNode(true) as Document, { keepClasses: true }).parse()
  if (!parsed?.content) return null
  const holder = doc.implementation.createHTMLDocument('')
  holder.body.innerHTML = parsed.content
  const markdown = tidy(td.turndown(holder.body.innerHTML))
  if (!markdown) return null
  const text = (holder.body.textContent ?? '').replace(/\s+/g, ' ').trim()
  const linked = Array.from(holder.querySelectorAll('a')).reduce((n, a) => n + (a.textContent ?? '').trim().length, 0)
  const shaped = text.length >= MIN_ARTICLE_TEXT && linked / text.length < 0.5 && holder.querySelector('table table') === null
  return { title: parsed.title ?? '', markdown: markdown.slice(0, MAX_MARKDOWN), shaped }
}

function attempt<T>(work: () => T): T | null {
  try {
    return work()
  } catch {
    return null
  }
}

export function extractPage(doc: Document, selection: Selection | null): Extraction {
  const td = converter()
  const quoted = selectionOf(doc, selection, td)
  const read = attempt(() => article(doc, td))
  return {
    url: doc.location?.href ?? doc.URL,
    title: (read?.title || doc.title || '').trim(),
    markdown: read?.markdown ?? null,
    selection: quoted,
    articleShaped: read?.shaped ?? false,
  }
}
