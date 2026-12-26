const HIDDEN = [
  'script', 'style', 'noscript', 'template', 'iframe', 'dialog', 'svg', 'button', 'input:not([type="checkbox"])', 'select', 'textarea', '.d-none', '[id^="DndDescribedBy"]', '[id^="DndLiveRegion"]',
  '[hidden]', '[aria-hidden="true"]', '.sr-only', '.visually-hidden', '.screen-reader-text', '.cdk-visually-hidden',
].join(', ')
const CHROME = 'nav, aside, header, footer, menu, [role="navigation"], [role="banner"], [role="contentinfo"], [role="complementary"], [role="toolbar"], [role="menu"]'
const DECORATION = /(?:^|[-_\s/])(avatar|avatars|userpic|profile[-_]?(?:pic|photo|image)|snoovatar|gravatar|emoji|icon|favicon|badge|award|spinner|placeholder|spacer|pixel|tracking)(?:[-_\s./s]|$)/i
const SMALL = 64

function decorative(img: HTMLImageElement): boolean {
  const src = img.getAttribute('src') ?? ''
  const hints = [img.getAttribute('class'), img.getAttribute('alt'), img.getAttribute('id'), img.parentElement?.getAttribute('class'), src.split('?')[0]]
  if (hints.some((h) => h && DECORATION.test(h))) return true
  if (/gravatar\.com|redditstatic\.com\/avatars|\/1x1\.|\/s\.gif/i.test(src)) return true
  const width = Number(img.getAttribute('width') ?? 0)
  const height = Number(img.getAttribute('height') ?? 0)
  return (width > 0 && width <= SMALL) || (height > 0 && height <= SMALL)
}

function lazySource(img: HTMLImageElement): void {
  const src = img.getAttribute('src') ?? ''
  if (src && !src.startsWith('data:')) return
  const real = img.getAttribute('data-src') ?? img.getAttribute('data-lazy-src') ?? img.getAttribute('data-original')
  if (real) img.setAttribute('src', real)
}

function renderedSmall(img: HTMLImageElement): boolean {
  const box = img.getBoundingClientRect?.()
  return !!box && box.width > 0 && box.width <= SMALL && box.height <= SMALL
}

export function cleanImages(root: ParentNode, live?: ParentNode): void {
  const shown = live ? Array.from(live.querySelectorAll('img')) : []
  Array.from(root.querySelectorAll('img')).forEach((img, i) => {
    lazySource(img)
    if (decorative(img) || (shown[i] && renderedSmall(shown[i]))) {
      const link = img.closest('a')
      img.remove()
      if (link && !link.textContent?.trim() && !link.querySelector('img')) link.remove()
    }
  })
}

export function strip(root: Element, extra?: string): Element {
  const copy = root.cloneNode(true) as Element
  cleanImages(copy, root)
  copy.querySelectorAll(extra ? `${HIDDEN}, ${extra}` : HIDDEN).forEach((e) => e.remove())
  return copy
}

export function cleanDocument(doc: Document): Document {
  const copy = doc.cloneNode(true) as Document
  cleanImages(copy, doc)
  copy.querySelectorAll(HIDDEN).forEach((e) => {
    if (e !== copy.body && e !== copy.documentElement && !e.querySelector('main, article')) e.remove()
  })
  return copy
}

function textLength(element: Element): number {
  return (element.textContent ?? '').replace(/\s+/g, ' ').trim().length
}

export function mainOf(doc: Document): Element {
  const found = Array.from(doc.querySelectorAll('main, [role="main"], article')).sort((a, b) => textLength(b) - textLength(a))[0]
  const body = doc.body
  return found && textLength(found) >= textLength(body) * 0.35 ? found : body
}

export function wholeOf(doc: Document): Element {
  const holder = mainOf(doc).cloneNode(true) as Element
  holder.querySelectorAll(CHROME).forEach((e) => e.remove())
  return holder
}

export function plainLength(element: Element): number {
  return textLength(element)
}
