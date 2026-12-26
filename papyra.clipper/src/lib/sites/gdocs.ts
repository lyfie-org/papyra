import { strip } from '../clean.ts'
import type { Site } from '../types.ts'
import { fetchText, markdownOf } from './shared.ts'

const BASE = /^(\/(?:a\/[^/]+\/)?document(?:\/u\/\d+)?\/d\/(?!e\/)[\w-]+)/

function realLink(href: string): string {
  try {
    const url = new URL(href)
    return url.hostname === 'www.google.com' && url.pathname === '/url' ? url.searchParams.get('q') ?? href : href
  } catch {
    return href
  }
}

function wrap(doc: Document, node: Element, tag: string): void {
  const holder = doc.createElement(tag)
  while (node.firstChild) holder.append(node.firstChild)
  node.append(holder)
}

function emphasise(doc: Document, root: Element): void {
  root.querySelectorAll('span[style]').forEach((span) => {
    if (!span.textContent?.trim()) return
    const style = span.getAttribute('style') ?? ''
    const heading = !!span.closest('h1, h2, h3, h4, h5, h6')
    if (/font-family:[^;]*(courier|consolas|mono)/i.test(style)) wrap(doc, span, 'code')
    if (heading) return
    if (/font-weight:\s*(700|bold)/.test(style)) wrap(doc, span, 'strong')
    if (/font-style:\s*italic/.test(style)) wrap(doc, span, 'em')
    if (/text-decoration:[^;]*line-through/.test(style)) wrap(doc, span, 'del')
  })
}

const levelOf = (list: Element) => Number(/lst-kix_[\w]+-(\d+)/.exec(list.getAttribute('class') ?? '')?.[1] ?? 0)

function nest(root: Element): void {
  const lists = Array.from(root.querySelectorAll(':scope > ul, :scope > ol'))
  let open: Element[] = []
  let previous: Element | null = null
  for (const list of lists) {
    if (previous && list.previousElementSibling !== previous) open = []
    const level = levelOf(list)
    const next = list.nextElementSibling
    const parent = level > 0 ? open[level - 1] ?? open[open.length - 1] : undefined
    const host = parent?.lastElementChild
    const sibling = open[level]
    open = open.slice(0, level)
    if (sibling && sibling.tagName === list.tagName) {
      sibling.append(...Array.from(list.children))
      list.remove()
      open[level] = sibling
    } else {
      if (host) host.append(list)
      open[level] = list
    }
    previous = next?.previousElementSibling ?? list
  }
}

export function fromDocHtml(doc: Document, html: string): string | null {
  const parsed = doc.implementation.createHTMLDocument('')
  parsed.documentElement.innerHTML = html
  const root = parsed.querySelector('.doc-content')
  if (!root) return null
  root.querySelectorAll('sup, style').forEach((e) => {
    if (e.tagName === 'STYLE' || e.querySelector('a[href^="#cmnt"]')) e.remove()
  })
  root.querySelectorAll('a[id^="cmnt"]').forEach((a) => a.closest('div')?.remove())
  root.querySelectorAll('a[href]').forEach((a) => {
    const href = a.getAttribute('href') ?? ''
    if (href.startsWith('#')) a.replaceWith(...Array.from(a.childNodes))
    else a.setAttribute('href', realLink(href))
  })
  emphasise(parsed, root)
  root.querySelectorAll('td > p, th > p, li > p').forEach((p) => {
    if (p.nextElementSibling) p.append(parsed.createElement('br'))
    p.replaceWith(...Array.from(p.childNodes))
  })
  nest(root)
  const copy = strip(root)
  return markdownOf(copy).replace(/(?<=\S)\*\*\*\*(?=\S)/g, '') || null
}

export const gdocs: Site = {
  matches: (url) => url.hostname === 'docs.google.com' && /\/(document|spreadsheets|presentation|drawings|forms)\//.test(url.pathname),
  async read(doc, url) {
    const title = doc.title.replace(/\s*[-–]\s*Google (Docs|Sheets|Slides|Drawings|Forms)\s*$/, '')
    const base = BASE.exec(url.pathname)?.[1]
    if (!base) {
      return /\/(spreadsheets|presentation|drawings)\//.test(url.pathname) && !/\/pub/.test(url.pathname)
        ? { kind: 'link', source: 'Google Drive', title, notice: 'canvas' }
        : null
    }
    const html = await fetchText(`${url.origin}${base}/mobilebasic`)
    const markdown = html ? fromDocHtml(doc, html) : null
    return markdown
      ? { kind: 'document', source: 'Google Docs', title, markdown }
      : { kind: 'link', source: 'Google Docs', title, notice: 'canvas' }
  },
}
