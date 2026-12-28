import { useSyncExternalStore } from 'react';

const LS_KEY = 'papyra-todo-remove';
const listeners = new Set<() => void>();

function read(): boolean {
  try {
    return localStorage.getItem(LS_KEY) !== 'no-ask';
  } catch {
    return true;
  }
}

let ask = read();

function subscribe(listener: () => void): () => void {
  listeners.add(listener);
  const onStorage = (e: StorageEvent) => {
    if (e.key !== LS_KEY && e.key !== null) return;
    ask = read();
    listener();
  };
  window.addEventListener('storage', onStorage);
  return () => {
    listeners.delete(listener);
    window.removeEventListener('storage', onStorage);
  };
}

export function setAskBeforeRemoving(next: boolean): void {
  ask = next;
  try {
    if (next) localStorage.removeItem(LS_KEY);
    else localStorage.setItem(LS_KEY, 'no-ask');
  } catch {
    ask = next;
  }
  listeners.forEach((l) => l());
}

export function useAskBeforeRemoving(): boolean {
  return useSyncExternalStore(subscribe, () => ask, () => true);
}
