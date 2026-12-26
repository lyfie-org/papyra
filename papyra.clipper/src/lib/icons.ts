import type { Kind } from './types.ts'

const PATHS: Record<Kind | 'selection' | 'bookmark', string[]> = {
  article: ['M4 4h16v16H4z', 'M8 9h8', 'M8 13h8', 'M8 17h5'],
  chat: ['M21 12a8 8 0 0 1-8 8H4l2-3a8 8 0 1 1 15-5z', 'M9 11h7', 'M9 14h4'],
  post: ['M4 5h16v11H9l-5 4z', 'M8 9h8', 'M8 12h6'],
  document: ['M6 3h9l4 4v14H6z', 'M14 3v5h5', 'M9 12h7', 'M9 16h7'],
  video: ['M3 6h18v12H3z', 'M10 9l5 3-5 3z'],
  page: ['M4 4h16v16H4z', 'M4 9h16', 'M9 9v11'],
  link: ['M10 14a4 4 0 0 0 6 0l3-3a4 4 0 0 0-6-6l-1 1', 'M14 10a4 4 0 0 0-6 0l-3 3a4 4 0 0 0 6 6l1-1'],
  selection: ['M7 4h10', 'M7 20h10', 'M12 4v16', 'M4 9H3v6h1', 'M20 9h1v6h-1'],
  bookmark: ['M6 4h12v16l-6-4-6 4z'],
}

export function icon(name: keyof typeof PATHS): SVGSVGElement {
  const space = 'http://www.w3.org/2000/svg'
  const svg = document.createElementNS(space, 'svg')
  svg.setAttribute('viewBox', '0 0 24 24')
  svg.setAttribute('class', 'icon')
  svg.setAttribute('aria-hidden', 'true')
  for (const d of PATHS[name]) {
    const path = document.createElementNS(space, 'path')
    path.setAttribute('d', d)
    svg.append(path)
  }
  return svg
}
