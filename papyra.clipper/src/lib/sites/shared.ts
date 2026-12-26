import { converter, toMarkdown } from '../markdown.ts'

export interface Reply {
  author: string
  body: string
  depth: number
  detail?: string
}

export const text = (element: Element | null | undefined) => (element?.textContent ?? '').replace(/\s+/g, ' ').trim()

export const one = (value: string) => value.replace(/[*_`[\]\\]/g, '\\$&')

export function byline(...parts: (string | null | undefined | false)[]): string {
  return parts.filter(Boolean).join(' · ')
}

export function day(value: string | number | null | undefined): string {
  if (value === null || value === undefined || value === '') return ''
  const date = new Date(value)
  return Number.isNaN(date.getTime()) ? '' : date.toLocaleDateString('en-GB', { day: 'numeric', month: 'short', year: 'numeric' })
}

export function quote(markdown: string, depth: number): string {
  if (depth <= 0) return markdown
  const lead = '> '.repeat(Math.min(depth, 4))
  return markdown.split('\n').map((line) => (lead + line).trimEnd()).join('\n')
}

export function thread(replies: Reply[], heading: string): string | null {
  if (replies.length === 0) return null
  const blocks = replies.map((r) => quote(`**${one(r.author)}**${r.detail ? ` · ${r.detail}` : ''}\n\n${r.body}`, r.depth))
  return `## ${heading}\n\n${blocks.join('\n\n')}`
}

export function markdownOf(element: Element): string {
  return toMarkdown(element, converter())
}

export const pause = (ms: number) => new Promise<void>((done) => setTimeout(done, ms))

export async function fetchText(address: string): Promise<string | null> {
  const page = (globalThis as { content?: { fetch?: typeof fetch } }).content
  const get = page?.fetch ? page.fetch.bind(page) : fetch
  try {
    const res = await get(address, { credentials: 'include', signal: AbortSignal.timeout(15_000) })
    return res.ok ? await res.text() : null
  } catch {
    return null
  }
}
