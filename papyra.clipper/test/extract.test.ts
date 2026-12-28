import { JSDOM } from 'jsdom'
import { describe, expect, it } from 'vitest'
import { extractPage } from '../src/lib/extract.ts'
import { FIXTURES } from './fixtures.ts'
import { fromJson } from '../src/lib/sites/reddit.ts'
import { countImages, countWords, stripImages } from '../src/lib/format.ts'

function page(name: keyof typeof FIXTURES, url = 'https://example.com/section/page') {
  const dom = new JSDOM(FIXTURES[name], { url })
  return { dom, doc: dom.window.document }
}

const read = (name: keyof typeof FIXTURES, url?: string) => extractPage(page(name, url).doc, null)

describe('extractPage', () => {
  it('keeps an article and drops the page around it', async () => {
    const got = await read('news')
    expect(got.articleShaped).toBe(true)
    expect(got.title).toContain('Rain expected')
    expect(got.url).toBe('https://example.com/section/page')
    expect(got.markdown).toContain('Part 1.')
    expect(got.markdown).toContain('![A cloud](https://example.com/img/cloud.jpg)')
    expect(got.markdown).toContain('[the forecast](https://example.com/forecast)')
    expect(got.markdown).not.toContain('Site search')
    expect(got.markdown).not.toContain('Related one')
    expect(got.markdown).not.toContain('track()')
  })

  it('fences code with its language, with or without a code element', async () => {
    const md = (await read('docs')).markdown!
    expect(md).toContain("```js\nconst res = await fetch('/x')\nif (!res.ok) throw res\n```")
    expect(md).toContain('```text\nline one\n  [[ -f x ]]\n```')
    expect(md).toContain('## A request')
    expect(md).toContain('| Option | Meaning |\n| --- | --- |\n| `a\\|b` | Either |')
  })

  it('turns a table without header cells into a markdown table, never raw HTML', async () => {
    const md = (await read('wiki')).markdown!
    expect(md).toContain('```\n# Heading\n*emphasis*\n```')
    expect(md).toContain('| Name | Year |\n| --- | --- |\n| GFM | 2017 |\n| CommonMark |  |')
    expect(md).not.toMatch(/<\/?(table|tbody|tr|td)\b/)
  })

  it('does not call a thread of layout tables an article, and leaks no HTML from it', async () => {
    const got = await read('forum')
    expect(got.markdown ?? '').not.toMatch(/<\/?(table|tbody|tr|td|center)\b/)
    expect(got.markdown ?? '').toContain('Comment 0')
  })

  it('still reads an essay that is laid out with a table', async () => {
    const got = await read('essay')
    expect(got.articleShaped).toBe(true)
    expect(got.markdown).toContain('Thought 8.')
    expect(got.markdown).not.toContain('<font')
  })

  it('says a page of headlines is not an article', async () => {
    expect((await read('links')).articleShaped).toBe(false)
  })

  it('takes the selection as markdown', async () => {
    const { dom, doc } = page('docs')
    const range = doc.createRange()
    range.selectNodeContents(doc.querySelector('h2')!.parentElement!)
    range.setStartBefore(doc.querySelector('h2')!)
    range.setEndAfter(doc.querySelector('pre')!)
    const selection = dom.window.getSelection()!
    selection.addRange(range)

    const got = await extractPage(doc, selection)

    expect(got.selection).toContain('## A request')
    expect(got.selection).toContain('```js')
    expect(got.selection).not.toContain('Part 1.')
  })

  it('has no selection when nothing is highlighted', async () => {
    const { dom, doc } = page('news')
    expect((await extractPage(doc, dom.window.getSelection())).selection).toBeNull()
  })

  it('leaves the page itself untouched', async () => {
    const { doc } = page('news')
    const before = doc.body.innerHTML
    await extractPage(doc, null)
    expect(doc.body.innerHTML).toBe(before)
  })
})

describe('pages that are not articles', () => {
  it('keeps every turn of a Gemini conversation, not just the longest one', async () => {
    const got = await read('gemini', 'https://gemini.google.com/app/abc')

    expect(got.kind).toBe('chat')
    expect(got.source).toBe('Gemini')
    expect(got.messages).toBe(4)
    expect(got.title).toBe('How do I prune roses?')
    expect(got.markdown).toContain('**You**\n\n> How do I prune roses?')
    expect(got.markdown).toContain('**Gemini**')
    expect(got.markdown).toContain('Answer one.')
    expect(got.markdown).toContain('Answer two, much longer.')
    expect(got.markdown).toContain('```python\nprint("prune")\n```')
    expect(got.markdown).not.toContain('You said')
    expect(got.markdown).not.toContain('Copy code')
    expect(got.markdown).not.toContain('Good response')
  })

  it('reads a ChatGPT conversation with its code language', async () => {
    const got = await read('chatgpt', 'https://chatgpt.com/c/abc')

    expect(got.messages).toBe(2)
    expect(got.title).toBe('Sorting a list')
    expect(got.markdown).toContain('```js\nlist.sort()\n```')
    expect(got.markdown).not.toContain('Copy code')
  })

  it('saves a Reddit post with its comments, without avatars or bot notes', async () => {
    const got = await read('reddit', 'https://www.reddit.com/r/bangalore/comments/abc123/commute/')

    expect(got.kind).toBe('post')
    expect(got.title).toBe('How do you commute?')
    expect(got.markdown).toContain('**r/bangalore** · u/asker · 2 Dec 2026 · 120 points')
    expect(got.markdown).toContain('I moved last week.')
    expect(got.replies).toContain('**u/rider** · 7 points\n\nTake the metro.')
    expect(got.replies).toContain('> **u/other** · 1 point\n>\n> Agreed.')
    expect(got.replies).not.toContain('I am a bot')
    expect(`${got.markdown}${got.replies}`).not.toContain('avatar')
    expect(got.repliesShown).toBe(2)
    expect(got.repliesTotal).toBe(40)
  })

  it('takes the whole page when the article finder only sees a fragment', async () => {
    const got = await read('fragment', 'https://app.example/thread/1')

    expect(got.kind).toBe('page')
    expect(got.markdown).toContain('Entry 1.')
    expect(got.markdown).toContain('Entry 9.')
    expect(got.markdown).not.toContain('Settings')
  })

  it('drops avatars and other tiny pictures from an article', async () => {
    const got = await read('avatars')

    expect(got.markdown).toContain('cloud.jpg')
    expect(got.markdown).not.toContain('avatar')
    expect(got.markdown).not.toContain('smile.png')
  })

  it('says so when a page is drawn where no clipper can read it', async () => {
    const got = await read('links', 'https://docs.google.com/spreadsheets/d/abc/edit')

    expect(got.kind).toBe('link')
    expect(got.notice).toBe('canvas')
    expect(got.markdown).toBeNull()
  })
})

describe('Reddit’s own data', () => {
  it('keeps the markdown people wrote', () => {
    const got = fromJson(JSON.stringify([
      { data: { children: [{ data: { title: 'T', author: 'a', subreddit_name_prefixed: 'r/x', score: 3, created_utc: 1764633600, selftext: '**bold** text', num_comments: 9, is_self: true, url: 'https://www.reddit.com/r/x/comments/1/t/' } }] } },
      { data: { children: [
        { kind: 't1', data: { author: 'b', body: '- one\n- two', score: 5, replies: { data: { children: [{ kind: 't1', data: { author: 'c', body: 'nested', score: 2 } }] } } } },
        { kind: 't1', data: { author: 'AutoModerator', body: 'rules', score: 1 } },
        { kind: 'more', data: {} },
      ] } },
    ]))!

    expect(got.markdown).toContain('**bold** text')
    expect(got.replies).toContain('- one\n- two')
    expect(got.replies).toContain('> nested')
    expect(got.replies).not.toContain('rules')
    expect(got.repliesShown).toBe(2)
  })

  it('refuses an answer that is not a post', () => {
    expect(fromJson('<html>blocked</html>')).toBeNull()
    expect(fromJson('{"error":403}')).toBeNull()
  })
})

describe('pictures and counting', () => {
  it('takes pictures out without touching code', () => {
    const md = 'Hello\n\n![a](https://x/a.png)\n\n[![b](https://x/b.png)](https://x)\n\nSee ![c](https://x/c.png) here\n\n```\n![kept](y)\n```'

    expect(stripImages(md)).toBe('Hello\n\nSee  here\n\n```\n![kept](y)\n```')
    expect(countImages(md)).toBe(3)
  })

  it('counts words, not addresses', () => {
    expect(countWords('## Two words\n\n[one](https://example.com/a-b-c)')).toBe(3)
  })
})
