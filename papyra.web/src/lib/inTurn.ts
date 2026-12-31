const tails = new Map<string, Promise<unknown>>();

function acrossTabs<T>(key: string, work: () => Promise<T>): Promise<T> {
  const locks = typeof navigator === 'undefined' ? undefined : navigator.locks;
  if (!locks) return work();
  return locks.request(`papyra-save:${key}`, work) as Promise<T>;
}

export function inTurn<T>(key: string, work: () => Promise<T>): Promise<T> {
  const run = () => acrossTabs(key, work);
  const mine = (tails.get(key) ?? Promise.resolve()).then(run, run);
  const tail = mine.catch(() => undefined).finally(() => {
    if (tails.get(key) === tail) tails.delete(key);
  });
  tails.set(key, tail);
  return mine;
}
