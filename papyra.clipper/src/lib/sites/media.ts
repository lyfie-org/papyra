import { strip } from '../clean.ts'
import type { Site } from '../types.ts'
import { byline, day, markdownOf, one, text, thread, type Reply } from './shared.ts'

export const youtube: Site = {
  matches: (url) => /(^|\.)youtube\.com$/.test(url.hostname) && url.pathname === '/watch',
  read(doc, url) {
    const id = url.searchParams.get('v')
    if (!id) return null
    const meta = (name: string) => doc.querySelector(`meta[name="${name}"], meta[property="${name}"]`)?.getAttribute('content') ?? ''
    const title = text(doc.querySelector('h1.ytd-watch-metadata')) || meta('og:title') || doc.title.replace(/ - YouTube$/, '')
    const channel = text(doc.querySelector('ytd-watch-metadata #channel-name a, #owner #channel-name a')) || doc.querySelector('link[itemprop="name"]')?.getAttribute('content') || ''
    const described = doc.querySelector('ytd-watch-metadata #description-inline-expander yt-attributed-string, ytd-watch-metadata #description yt-attributed-string')
    const description = ((described as HTMLElement | null | undefined)?.innerText ?? described?.textContent ?? '').trim() || meta('og:description')
    return {
      kind: 'video',
      source: 'YouTube',
      title,
      markdown: [
        channel && `**${one(channel)}**`,
        `![](https://i.ytimg.com/vi/${encodeURIComponent(id)}/hqdefault.jpg)`,
        description.split('\n').map((l) => l.trim()).join('\n'),
      ].filter(Boolean).join('\n\n'),
    }
  },
}

export const twitter: Site = {
  matches: (url) => /^(x|twitter)\.com$/.test(url.hostname.replace(/^www\./, '')) && /\/status\/\d+/.test(url.pathname),
  read(doc, url) {
    const id = /\/status\/(\d+)/.exec(url.pathname)![1]
    const posts = Array.from(doc.querySelectorAll('article[data-testid="tweet"]'))
    const main = posts.find((p) => p.querySelector(`a[href$="/status/${id}"] time`)) ?? posts[0]
    if (!main) return null
    const who = (post: Element) => {
      const name = post.querySelector('[data-testid="User-Name"]')
      const handle = Array.from(name?.querySelectorAll('span') ?? []).map((s) => text(s)).find((s) => s.startsWith('@'))
      return byline(text(name?.querySelector('a span')), handle) || 'Someone'
    }
    const said = (post: Element) => {
      const words = post.querySelector('[data-testid="tweetText"]')
      const written = words ? markdownOf(strip(words)) : ''
      const photos = Array.from(post.querySelectorAll('[data-testid="tweetPhoto"] img')).map((i) => `![](${i.getAttribute('src')})`)
      return [written, ...photos].filter(Boolean).join('\n\n')
    }
    const replies: Reply[] = posts.slice(posts.indexOf(main) + 1).map((p) => ({ author: who(p), body: said(p), depth: 0 })).filter((r) => r.body)
    const author = who(main)
    const words = text(main.querySelector('[data-testid="tweetText"]'))
    return {
      kind: 'post',
      source: 'X',
      title: words ? `${author.split(' · ')[0]}: ${words.slice(0, 80)}` : `Post by ${author}`,
      markdown: [byline(`**${one(author)}**`, day(main.querySelector('time')?.getAttribute('datetime'))), said(main)].filter(Boolean).join('\n\n'),
      replies: thread(replies, 'Replies'),
      repliesLabel: 'replies',
      repliesShown: replies.length,
      repliesTotal: replies.length,
    }
  },
}
