import type { Problem } from './lib/server.ts'

export const TEXT = {
  menuSelection: 'Clip selection to Papyra',
  notClippable: 'Browser pages and extension pages can’t be clipped. Open a website and try again.',
  unreadable: 'Papyra couldn’t read this page, so only the link can be saved. Reloading the page usually fixes it.',
  noSelection: 'Select some text on the page first.',
  reading: 'Reading the page…',
  readingChat: 'Reading the conversation…',
  saving: 'Saving…',
  sending: 'Sending to your server…',
  sendingPictures: 'Saving the pictures…',
  saved: 'Saved to Papyra.',
  savedTo: (collection: string) => `Saved to ${collection}`,
  savedPictures: (n: number) => `${n} ${n === 1 ? 'picture' : 'pictures'} copied`,
  already: 'Already in Papyra',
  alreadyWhy: 'You saved this page before.',
  save: 'Save to Papyra',
  connected: 'Connected.',
  waiting: 'Waiting for you to allow it in Papyra…',
  expired: 'That took too long. Choose Connect again.',
  badAddress: 'Enter your server’s address, like https://papyra.example.com.',
  noPermission: 'Without permission for that address the clipper can’t reach your server.',
  notPapyra: 'That address answered, but not like a Papyra server.',
  exposed: 'This address isn’t encrypted: your key and everything you clip travel in the clear.',
  checking: 'Checking your server…',
  testOk: 'Your server answered and the key works.',
  disconnected: 'Disconnected. Delete the key in Papyra under Settings → API Keys too.',
  badKey: 'That isn’t a clipper key. It starts with papyra_c_.',
} as const

export function problemText(problem: Problem, detail?: string): string {
  switch (problem) {
    case 'unreachable': return 'Couldn’t reach your server. Check that it’s running and the address is right.'
    case 'key': return 'Your server doesn’t accept this key any more. Connect again.'
    case 'scope': return 'This key isn’t allowed to save clips. Connect again.'
    case 'tooLarge': return 'This page is too large to save. Select the part you want, or save the link.'
    case 'busy': return 'Too many clips at once. Wait a minute and try again.'
    case 'invalid': return detail && detail !== problem ? detail : 'Your server couldn’t save that.'
    default: return 'Your server had a problem saving that. Try again.'
  }
}
