const LIMIT = 4000

const clean = (line: string) => line
  .replace(/!\[[^\]]*\]\([^)]*\)/g, '🖼 ')
  .replace(/\[([^\]]*)\]\([^)]*\)/g, '$1')
  .replace(/(\*\*|__|~~|`)/g, '')
  .replace(/(^|\s)_([^_]+)_(?=\s|[.,;:!?]|$)/g, '$1$2')
  .replace(/\\([\\`*_{}[\]()#+\-.!>])/g, '$1')

export function renderPreview(into: HTMLElement, markdown: string): void {
  into.replaceChildren()
  let code = false
  for (const line of markdown.slice(0, LIMIT).split('\n')) {
    if (/^[\s>]*(```|~~~)/.test(line)) {
      code = !code
      continue
    }
    const row = document.createElement('p')
    const quoted = /^(\s*>\s?)+/.exec(line)?.[0] ?? ''
    const rest = line.slice(quoted.length)
    if (quoted) row.classList.add('is-quote')
    if (code) {
      row.classList.add('is-code')
      row.textContent = rest
    } else if (/^#{1,6}\s/.test(rest)) {
      row.classList.add('is-heading')
      row.textContent = clean(rest.replace(/^#+\s+/, ''))
    } else {
      row.textContent = clean(rest)
    }
    if (row.textContent?.trim()) into.append(row)
  }
  if (markdown.length > LIMIT) {
    const more = document.createElement('p')
    more.className = 'is-more'
    more.textContent = '…and more'
    into.append(more)
  }
}
