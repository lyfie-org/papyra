import { claim } from './server.ts'
import { forget, load, save } from './store.ts'

export type PairState = 'none' | 'waiting' | 'connected' | 'expired'

export async function finishPairing(now: number = Date.now()): Promise<PairState> {
  const { pending } = await load()
  if (!pending) return 'none'
  if (now > pending.expires) {
    await forget(['pending'])
    return 'expired'
  }
  const token = await claim(pending.server, pending.verifier)
  if (!token) return 'waiting'
  await save({ server: pending.server, key: token })
  await forget(['pending'])
  return 'connected'
}
