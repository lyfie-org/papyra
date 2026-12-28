import { strip } from '../clean.ts'
import type { Site, SiteResult } from '../types.ts'
import { byline, day, fetchText, markdownOf, one, text, thread, type Reply } from './shared.ts'

const MAX_REPLIES = 200
const BOTS = /^(AutoModerator|\[deleted\])$/i

interface Data {
  [key: string]: unknown
}

const str = (v: unknown) => (typeof v === 'string' ? v : '')
const num = (v: unknown) => (typeof v === 'number' ? v : 0)
const points = (n: number) => `${n} ${n === 1 ? 'point' : 'points'}`
const picture = (url: string) => /^https:\/\/(i\.redd\.it|preview\.redd\.it|i\.imgur\.com)\//.test(url) && !/\.gifv(\?|$)/.test(url)

function header(sub: string, author: string, when: string, score: number): string {
  return byline(sub && `**${one(sub)}**`, author && `u/${one(author)}`, when, points(score))
}

function gallery(post: Data): string[] {
  const media = (post.media_metadata ?? {}) as Record<string, { m?: string }>
  const items = ((post.gallery_data ?? {}) as { items?: { media_id: string }[] }).items ?? []
  return items.flatMap(({ media_id }) => {
    const type = media[media_id]?.m?.split('/')[1]
    return type ? [`![](https://i.redd.it/${media_id}.${type === 'jpeg' ? 'jpg' : type})`] : []
  })
}

function walk(children: unknown, depth: number, out: Reply[]): void {
  if (!Array.isArray(children)) return
  for (const child of children as { kind?: string; data?: Data }[]) {
    if (out.length >= MAX_REPLIES) return
    if (child.kind !== 't1' || !child.data) continue
    const data = child.data
    const body = str(data.body).trim()
    if (body && !/^\[(deleted|removed)\]$/.test(body) && !BOTS.test(str(data.author))) {
      out.push({ author: `u/${str(data.author)}`, body, depth, detail: points(num(data.score)) })
    }
    walk((data.replies as { data?: { children?: unknown } } | undefined)?.data?.children, depth + 1, out)
  }
}

export function fromJson(json: string): SiteResult | null {
  let listing: { data?: { children?: { data?: Data }[] } }[]
  try {
    listing = JSON.parse(json)
  } catch {
    return null
  }
  const post = Array.isArray(listing) ? listing[0]?.data?.children?.[0]?.data : undefined
  if (!post || !str(post.title)) return null
  const link = str(post.url_overridden_by_dest) || str(post.url)
  const parts = [header(str(post.subreddit_name_prefixed), str(post.author), day(num(post.created_utc) * 1000), num(post.score))]
  if (str(post.selftext).trim()) parts.push(str(post.selftext).trim())
  const images = gallery(post)
  if (images.length) parts.push(images.join('\n\n'))
  else if (picture(link)) parts.push(`![](${link})`)
  else if (link && !post.is_self) parts.push(`Link: ${link}`)
  const replies: Reply[] = []
  walk(listing[1]?.data?.children, 0, replies)
  return {
    kind: 'post',
    source: 'Reddit',
    title: str(post.title),
    markdown: parts.join('\n\n'),
    replies: thread(replies, 'Comments'),
    repliesShown: replies.length,
    repliesTotal: num(post.num_comments),
  }
}

export function fromDom(doc: Document): SiteResult | null {
  const post = doc.querySelector('shreddit-post')
  if (!post) return fromOld(doc)
  const at = (name: string) => post.getAttribute(name) ?? ''
  const parts = [header(at('subreddit-prefixed-name'), at('author'), day(at('created-timestamp')), Number(at('score')) || 0)]
  const body = post.querySelector('shreddit-post-text-body [property="schema:articleBody"], shreddit-post-text-body [id$="-post-rtjson-content"], [slot="text-body"] .md')
  if (body) parts.push(markdownOf(strip(body)))
  const images = new Set<string>()
  post.querySelectorAll('[slot="post-media-container"] img').forEach((img) => {
    const src = img.getAttribute('src') || img.getAttribute('data-lazy-src') || ''
    if (picture(src) && !/blur|background/i.test(img.getAttribute('class') ?? '')) images.add(src)
  })
  if (images.size) parts.push([...images].map((src) => `![](${src})`).join('\n\n'))
  else if (at('post-type') === 'link' && at('content-href')) parts.push(`Link: ${at('content-href')}`)

  const replies: Reply[] = []
  for (const comment of Array.from(doc.querySelectorAll('shreddit-comment')).slice(0, MAX_REPLIES)) {
    const own = Array.from(comment.querySelectorAll('[slot="comment"]')).find((e) => e.closest('shreddit-comment') === comment)
    const author = comment.getAttribute('author') ?? ''
    if (!own || !author || BOTS.test(author)) continue
    const written = markdownOf(strip(own))
    if (written) replies.push({ author: `u/${author}`, body: written, depth: Number(comment.getAttribute('depth')) || 0, detail: points(Number(comment.getAttribute('score')) || 0) })
  }
  return {
    kind: 'post',
    source: 'Reddit',
    title: at('post-title'),
    markdown: parts.filter(Boolean).join('\n\n'),
    replies: thread(replies, 'Comments'),
    repliesShown: replies.length,
    repliesTotal: Number(at('comment-count')) || replies.length,
  }
}

function fromOld(doc: Document): SiteResult | null {
  const post = doc.querySelector('#siteTable .thing.link')
  if (!post) return null
  const parts = [byline(post.getAttribute('data-subreddit-prefixed'), post.getAttribute('data-author') && `u/${post.getAttribute('data-author')}`)]
  const body = post.querySelector('.usertext-body .md')
  if (body) parts.push(markdownOf(strip(body)))
  const replies: Reply[] = []
  for (const comment of Array.from(doc.querySelectorAll('.commentarea .thing.comment')).slice(0, MAX_REPLIES)) {
    const author = comment.getAttribute('data-author') ?? ''
    const own = comment.querySelector(':scope > .entry .usertext-body .md')
    if (!own || !author || BOTS.test(author)) continue
    let depth = 0
    for (let up = comment.parentElement?.closest('.thing.comment'); up; up = up.parentElement?.closest('.thing.comment')) depth++
    replies.push({ author: `u/${author}`, body: markdownOf(strip(own)), depth })
  }
  return {
    kind: 'post',
    source: 'Reddit',
    title: text(post.querySelector('a.title')),
    markdown: parts.filter(Boolean).join('\n\n'),
    replies: thread(replies, 'Comments'),
    repliesShown: replies.length,
    repliesTotal: Number(post.getAttribute('data-comments-count')) || replies.length,
  }
}

export const reddit: Site = {
  matches: (url) => /(^|\.)reddit\.com$/.test(url.hostname) && /\/comments\/[a-z0-9]+/i.test(url.pathname),
  async read(doc, url) {
    const json = await fetchText(`${url.origin}${url.pathname.replace(/\/$/, '')}.json?raw_json=1&limit=200&sort=top`)
    return (json ? fromJson(json) : null) ?? fromDom(doc)
  },
}
