import { strip } from '../clean.ts'
import type { Site, SiteResult } from '../types.ts'
import { markdownOf, pause, quote, text } from './shared.ts'

interface Chat {
  name: string
  host: RegExp
  turns: string
  isUser(turn: Element): boolean
  body(turn: Element, user: boolean): Element
  title(doc: Document): string
}

const NOISE = '.code-block-decoration, [class*="action"], [class*="toolbar"], [class*="feedback"], [data-testid*="action"], sources-carousel, source-footnote, model-thoughts, .model-thoughts, [data-testid*="thought"]'

export const CHATS: Chat[] = [
  {
    name: 'Gemini',
    host: /^(gemini\.google\.com|g\.co)$/,
    turns: 'user-query, model-response',
    isUser: (t) => t.tagName === 'USER-QUERY',
    body: (t, user) => t.querySelector(user ? '.query-text' : 'message-content .markdown, message-content, .markdown') ?? t,
    title: (d) => text(d.querySelector('[data-test-id="conversation-title"], .conversation-title.selected, share-title-section h1, .share-title-section h1')),
  },
  {
    name: 'ChatGPT',
    host: /^(chatgpt\.com|chat\.openai\.com)$/,
    turns: '[data-message-author-role="user"], [data-message-author-role="assistant"]',
    isUser: (t) => t.getAttribute('data-message-author-role') === 'user',
    body: (t, user) => t.querySelector(user ? '.whitespace-pre-wrap' : '.markdown') ?? t,
    title: (d) => d.title.replace(/^ChatGPT\s*[-–]?\s*/, '').trim(),
  },
  {
    name: 'Claude',
    host: /^claude\.ai$/,
    turns: '[data-testid="user-message"], .font-claude-response, .font-claude-message',
    isUser: (t) => t.getAttribute('data-testid') === 'user-message',
    body: (t) => t,
    title: (d) => d.title.replace(/\s*[-–]\s*Claude$/, '').trim(),
  },
]

function scroller(element: Element): Element | null {
  for (let node = element.parentElement; node; node = node.parentElement) {
    if (node.scrollHeight > node.clientHeight + 40 && node.scrollTop > 0) return node
  }
  return null
}

async function loadEarlier(doc: Document, turns: string): Promise<void> {
  const first = doc.querySelector(turns)
  const box = first ? scroller(first) : null
  if (!box) return
  const fromEnd = box.scrollHeight - box.scrollTop
  let seen = doc.querySelectorAll(turns).length
  let quiet = 0
  for (let round = 0; round < 25 && quiet < 2; round++) {
    box.scrollTop = 0
    await pause(600)
    const now = doc.querySelectorAll(turns).length
    quiet = now > seen ? 0 : quiet + 1
    seen = now
  }
  box.scrollTop = box.scrollHeight - fromEnd
}

function withLanguages(turn: Element): void {
  turn.querySelectorAll('code-block, .code-block').forEach((block) => {
    const label = text(block.querySelector('.code-block-decoration span')).toLowerCase()
    const code = block.querySelector('code')
    if (code && /^[a-z0-9+#-]{1,16}$/.test(label) && !/language-/.test(code.className)) code.classList.add(`language-${label}`)
  })
}

function readChat(chat: Chat, doc: Document): SiteResult | null {
  const turns = Array.from(doc.querySelectorAll(chat.turns)).filter((t) => !t.parentElement?.closest(chat.turns))
  const blocks: string[] = []
  let first = ''
  let messages = 0
  for (const turn of turns) {
    const user = chat.isUser(turn)
    const copy = turn.cloneNode(true) as Element
    withLanguages(copy)
    const body = markdownOf(strip(chat.body(copy, user), NOISE))
    if (!body) continue
    messages++
    if (user && !first) first = text(chat.body(copy, user))
    blocks.push(user ? `**You**\n\n${quote(body, 1)}` : `**${chat.name}**\n\n${body}`)
  }
  if (messages === 0) return null
  const named = chat.title(doc)
  const title = named && !/^(google )?(gemini|chatgpt|claude)$/i.test(named) ? named : first.replace(/^You said\s*/i, '').slice(0, 90)
  return { kind: 'chat', source: chat.name, title, markdown: blocks.join('\n\n'), messages }
}

export const chats: Site[] = CHATS.map((chat) => ({
  matches: (url) => chat.host.test(url.hostname),
  async read(doc) {
    await loadEarlier(doc, chat.turns)
    return readChat(chat, doc)
  },
}))
