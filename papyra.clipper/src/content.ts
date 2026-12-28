import { extractPage } from './lib/extract.ts'

Object.assign(globalThis, { __papyraExtract: () => extractPage(document, window.getSelection()) })
