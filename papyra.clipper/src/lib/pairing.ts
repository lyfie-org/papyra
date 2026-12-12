function hex(bytes: Uint8Array): string {
  return Array.from(bytes, (b) => b.toString(16).padStart(2, '0')).join('')
}

export function newVerifier(): string {
  return hex(crypto.getRandomValues(new Uint8Array(32)))
}

export async function challengeOf(verifier: string): Promise<string> {
  return hex(new Uint8Array(await crypto.subtle.digest('SHA-256', new TextEncoder().encode(verifier))))
}

export function displayCode(challenge: string): string {
  const code = challenge.slice(0, 6).toUpperCase()
  return `${code.slice(0, 3)}-${code.slice(3)}`
}

export function connectUrl(server: string, challenge: string, name: string): string {
  const query = new URLSearchParams({ challenge, name })
  return `${server}/connect-clipper?${query.toString()}`
}
