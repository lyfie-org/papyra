export interface Pending {
  verifier: string
  challenge: string
  server: string
  expires: number
}

export interface Settings {
  server?: string
  key?: string
  collection?: string
  saveImages?: boolean
  replies?: boolean
  pending?: Pending
}

export const PAIRING_MS = 10 * 60 * 1000

export async function load(): Promise<Settings> {
  return (await chrome.storage.local.get(['server', 'key', 'collection', 'saveImages', 'replies', 'pending'])) as Settings
}

export async function save(patch: Partial<Settings>): Promise<void> {
  await chrome.storage.local.set(patch)
}

export async function forget(keys: (keyof Settings)[]): Promise<void> {
  await chrome.storage.local.remove(keys)
}
