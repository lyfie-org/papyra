import TurndownService from 'turndown'
import { strikethrough, taskListItems } from 'turndown-plugin-gfm'

export const MAX_MARKDOWN = 1_900_000
export const MAX_SELECTION = 190_000

function codeText(node: Element): string {
  if (node.nodeName === 'BR') return '\n'
  if (node.nodeType === 3) return node.textContent ?? ''
  let text = ''
  node.childNodes.forEach((child) => {
    if (child.nodeType === 3) text += child.textContent ?? ''
    else if (child.nodeType === 1 && child.nodeName !== 'BUTTON') text += codeText(child as Element)
  })
  return /^(DIV|P|LI)$/.test(node.nodeName) && !text.endsWith('\n') ? `${text}\n` : text
}

function languageOf(...nodes: (Element | null)[]): string {
  for (const node of nodes) {
    if (!node) continue
    const found = /(?:^|\s)(?:language|lang|highlight-source)-([\w+#-]+)/.exec(node.getAttribute('class') ?? '')?.[1]
    if (found) return found
    const set = node.getAttribute('data-language')
    if (set && /^[\w+#-]+$/.test(set)) return set
  }
  return ''
}

export function converter(): TurndownService {
  const td = new TurndownService({ headingStyle: 'atx', codeBlockStyle: 'fenced', bulletListMarker: '-', emDelimiter: '_' })
  td.use([strikethrough, taskListItems])
  td.remove(['script', 'style', 'noscript', 'iframe', 'button', 'select', 'textarea'])
  td.addRule('codeBlock', {
    filter: (node) => node.nodeName === 'PRE',
    replacement: (_content, node) => {
      const element = node as unknown as Element
      const code = element.querySelector('code, .cm-content')
      const language = languageOf(code, element, element.parentElement)
      const text = codeText(code ?? element).replace(/\n+$/, '')
      if (!text.trim()) return ''
      const fence = text.includes('```') ? '~~~' : '```'
      return `\n\n${fence}${language}\n${text}\n${fence}\n\n`
    },
  })
  td.addRule('emptyImage', {
    filter: (node) => node.nodeName === 'IMG' && !/^(?!data:|blob:)./.test(node.getAttribute('src') ?? ''),
    replacement: () => '',
  })
  td.addRule('emptyLink', {
    filter: (node) => node.nodeName === 'A' && !node.textContent?.trim() && !node.querySelector('img'),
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

export function tidy(markdown: string): string {
  return markdown
    .replace(/\u00a0/g, ' ')
    .replace(/[ \t]+\n/g, '\n')
    .replace(/^(\s*(?:[-*+]|\d+\.)) {2,}/gm, '$1 ')
    .replace(/\n{3,}/g, '\n\n')
    .trim()
}

export function toMarkdown(node: Element | string, td: TurndownService = converter()): string {
  return tidy(td.turndown(typeof node === 'string' ? node : node.innerHTML))
}
