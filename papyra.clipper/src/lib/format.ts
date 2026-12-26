const FENCE = /^[\s>]*(`{3,}|~{3,})/
const LINKED_IMAGE = /\[\s*!\[[^\]]*\]\([^)]*\)\s*\]\([^)]*\)/g
const IMAGE = /!\[[^\]]*\]\([^)]*\)/g

function outsideCode(markdown: string, change: (line: string) => string | null): string {
  let open: string | null = null
  const out: string[] = []
  for (const line of markdown.split('\n')) {
    const marker = FENCE.exec(line)?.[1]
    if (marker) {
      if (open === null) open = marker
      else if (marker[0] === open[0] && marker.length >= open.length) open = null
      out.push(line)
      continue
    }
    if (open !== null) {
      out.push(line)
      continue
    }
    const changed = change(line)
    if (changed !== null) out.push(changed)
  }
  return out.join('\n')
}

export function stripImages(markdown: string): string {
  return outsideCode(markdown, (line) => {
    const next = line.replace(LINKED_IMAGE, '').replace(IMAGE, '')
    if (next === line) return line
    return /^[\s>*_-]*$/.test(next) ? null : next.trimEnd()
  })
    .replace(/\n{3,}/g, '\n\n')
    .trim()
}

export function countImages(markdown: string): number {
  let count = 0
  outsideCode(markdown, (line) => {
    count += line.match(IMAGE)?.length ?? 0
    return line
  })
  return count
}

export function countWords(markdown: string): number {
  const text = markdown
    .replace(IMAGE, ' ')
    .replace(/\]\([^)]*\)/g, ']')
    .replace(/[#>*_`|[\]-]+/g, ' ')
  return text.split(/\s+/).filter((w) => /[\p{L}\p{N}]/u.test(w)).length
}
