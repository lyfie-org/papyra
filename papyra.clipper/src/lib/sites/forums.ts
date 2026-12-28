import { strip } from '../clean.ts'
import type { Site } from '../types.ts'
import { byline, day, markdownOf, one, text, thread, type Reply } from './shared.ts'

const MAX_REPLIES = 200

const body = (element: Element | null | undefined, noise?: string) => (element ? markdownOf(strip(element, noise)) : '')

export const github: Site = {
  matches: (url) => url.hostname === 'github.com' && /^\/[^/]+\/[^/]+\/(issues|pull|discussions)\/\d+/.test(url.pathname),
  read(doc, url) {
    const bodies = Array.from(doc.querySelectorAll('[data-testid="issue-body"] [data-testid="markdown-body"], [data-testid="issue-viewer-comments-container"] [data-testid="markdown-body"], .js-discussion .comment-body, .discussion-timeline .comment-body'))
    if (bodies.length === 0) return null
    const authorOf = (element: Element) => {
      const box = element.closest('[data-testid="issue-body"], [data-testid^="comment-viewer"], .react-issue-comment, .timeline-comment, .js-comment')
      return text(box?.querySelector('[data-testid="issue-body-header-author"], [data-testid="avatar-link"] ~ a, [data-testid="author-link"], a.author')) || 'Someone'
    }
    const [first, ...rest] = bodies
    const replies: Reply[] = rest.slice(0, MAX_REPLIES).map((e) => ({ author: authorOf(e), body: body(e), depth: 0 })).filter((r) => r.body)
    const [, owner, repo, , number] = url.pathname.split('/')
    const title = text(doc.querySelector('[data-testid="issue-title"], .js-issue-title, .gh-header-title .markdown-title')) || doc.title
    return {
      kind: 'post',
      source: 'GitHub',
      title,
      markdown: [byline(`**${one(`${owner}/${repo}`)}** #${number}`, one(authorOf(first))), body(first)].join('\n\n'),
      replies: thread(replies, 'Comments'),
      repliesShown: replies.length,
      repliesTotal: replies.length,
    }
  },
}

export const stackExchange: Site = {
  matches: (url) => /(^|\.)(stackoverflow|stackexchange|superuser|serverfault|askubuntu|mathoverflow)\.(com|net)$/.test(url.hostname) && /^\/questions\/\d+/.test(url.pathname),
  read(doc) {
    const question = doc.querySelector('#question .js-post-body')
    if (!question) return null
    const replies: Reply[] = Array.from(doc.querySelectorAll('#answers .answer')).slice(0, 30).map((answer) => ({
      author: text(answer.querySelector('[itemprop="author"] a, .user-details a')) || 'Someone',
      detail: byline(`${answer.getAttribute('data-score') ?? '0'} votes`, answer.classList.contains('accepted-answer') && 'accepted'),
      body: body(answer.querySelector('.js-post-body')),
      depth: 0,
    }))
    const tags = Array.from(doc.querySelectorAll('#question .post-tag')).map((t) => text(t))
    return {
      kind: 'post',
      source: 'Stack Exchange',
      title: text(doc.querySelector('#question-header h1')),
      markdown: [byline(...tags.map((t) => `\`${t}\``)), body(question)].filter(Boolean).join('\n\n'),
      replies: thread(replies, 'Answers'),
      repliesLabel: 'answers',
      repliesShown: replies.length,
      repliesTotal: replies.length,
    }
  },
}

export const hackerNews: Site = {
  matches: (url) => url.hostname === 'news.ycombinator.com' && url.pathname === '/item',
  read(doc) {
    const top = doc.querySelector('table.fatitem')
    if (!top) return null
    const titled = top.querySelector<HTMLAnchorElement>('.titleline > a')
    const rows = Array.from(doc.querySelectorAll('table.comment-tree tr.comtr'))
    const replies: Reply[] = rows.slice(0, MAX_REPLIES).map((row) => ({
      author: text(row.querySelector('.hnuser, .comhead a[href^="user?id="]')) || 'Someone',
      body: body(row.querySelector('.commtext'), '.reply'),
      depth: Number(row.querySelector('.ind')?.getAttribute('indent')) || 0,
    })).filter((r) => r.body)
    const own = body(top.querySelector('.toptext, .commtext'))
    const link = titled && !titled.getAttribute('href')?.startsWith('item?') ? `Link: ${titled.href}` : ''
    const head = byline(text(top.querySelector('.hnuser, .subline a[href^="user?id="]')), day(top.querySelector('.age')?.getAttribute('title')?.split(' ')[0]), text(top.querySelector('.score')))
    return {
      kind: 'post',
      source: 'Hacker News',
      title: text(titled) || text(doc.querySelector('title')),
      markdown: [head, link, own].filter(Boolean).join('\n\n'),
      replies: thread(replies, 'Comments'),
      repliesShown: replies.length,
      repliesTotal: rows.length,
    }
  },
}
