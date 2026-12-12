import { JSDOM } from 'jsdom'
import { describe, expect, it } from 'vitest'
import { extractPage } from '../src/lib/extract.ts'
import { FIXTURES } from './fixtures.ts'

function page(name: keyof typeof FIXTURES, url = 'https://example.com/section/page') {
  const dom = new JSDOM(FIXTURES[name], { url })
  return { dom, doc: dom.window.document }
}

const read = (name: keyof typeof FIXTURES) => extractPage(page(name).doc, null)

describe('extractPage', () => {
  it('keeps an article and drops the page around it', () => {
    const got = read('news')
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

  it('fences code with its language, with or without a code element', () => {
    const md = read('docs').markdown!
    expect(md).toContain("```js\nconst res = await fetch('/x')\nif (!res.ok) throw res\n```")
    expect(md).toContain('```text\nline one\n  [[ -f x ]]\n```')
    expect(md).toContain('## A request')
    expect(md).toContain('| Option | Meaning |\n| --- | --- |\n| `a\\|b` | Either |')
  })

  it('turns a table without header cells into a markdown table, never raw HTML', () => {
    const md = read('wiki').markdown!
    expect(md).toContain('```\n# Heading\n*emphasis*\n```')
    expect(md).toContain('| Name | Year |\n| --- | --- |\n| GFM | 2017 |\n| CommonMark |  |')
    expect(md).not.toMatch(/<\/?(table|tbody|tr|td)\b/)
  })

  it('does not call a thread of layout tables an article, and leaks no HTML from it', () => {
    const got = read('forum')
    expect(got.markdown ?? '').not.toMatch(/<\/?(table|tbody|tr|td|center)\b/)
    expect(got.markdown ?? '').toContain('Comment 0')
  })

  it('still reads an essay that is laid out with a table', () => {
    const got = read('essay')
    expect(got.articleShaped).toBe(true)
    expect(got.markdown).toContain('Thought 8.')
    expect(got.markdown).not.toContain('<font')
  })

  it('says a page of headlines is not an article', () => {
    expect(read('links').articleShaped).toBe(false)
  })

  it('takes the selection as markdown', () => {
    const { dom, doc } = page('docs')
    const range = doc.createRange()
    range.selectNodeContents(doc.querySelector('h2')!.parentElement!)
    range.setStartBefore(doc.querySelector('h2')!)
    range.setEndAfter(doc.querySelector('pre')!)
    const selection = dom.window.getSelection()!
    selection.addRange(range)

    const got = extractPage(doc, selection)

    expect(got.selection).toContain('## A request')
    expect(got.selection).toContain('```js')
    expect(got.selection).not.toContain('Part 1.')
  })

  it('has no selection when nothing is highlighted', () => {
    const { dom, doc } = page('news')
    expect(extractPage(doc, dom.window.getSelection()).selection).toBeNull()
  })

  it('leaves the page itself untouched', () => {
    const { doc } = page('news')
    const before = doc.body.innerHTML
    extractPage(doc, null)
    expect(doc.body.innerHTML).toBe(before)
  })
})
