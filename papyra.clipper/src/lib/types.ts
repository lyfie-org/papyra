export type Kind = 'article' | 'chat' | 'post' | 'document' | 'video' | 'page' | 'link'

export interface Extraction {
  url: string
  title: string
  kind: Kind
  source: string
  markdown: string | null
  whole: string | null
  selection: string | null
  replies: string | null
  repliesLabel: 'comments' | 'answers' | 'replies'
  repliesShown: number
  repliesTotal: number
  messages: number
  notice: 'canvas' | 'partial' | null
  articleShaped: boolean
}

export type SiteResult = Partial<Extraction> & { kind: Kind; source: string }

export interface Site {
  matches(url: URL): boolean
  read(doc: Document, url: URL): Promise<SiteResult | null> | SiteResult | null
}
