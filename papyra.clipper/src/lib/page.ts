import type { Extraction } from './extract.ts'

export async function readPage(tabId: number): Promise<Extraction | null> {
  try {
    await chrome.scripting.executeScript({ target: { tabId }, files: ['content.js'] })
    const [frame] = await chrome.scripting.executeScript({
      target: { tabId },
      func: () => (globalThis as unknown as { __papyraExtract?: () => unknown }).__papyraExtract?.() ?? null,
    })
    return (frame?.result as Extraction | null | undefined) ?? null
  } catch {
    return null
  }
}
