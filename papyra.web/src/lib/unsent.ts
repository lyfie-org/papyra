import { flushJournalOutbox } from './journalApi';
import { flushOutbox } from './notesApi';
import {
  pendingJournalWrites, pendingWrites, removeJournalWrite, removeWrite, retryJournalWrite, retryWrite, type Refusal,
} from './outbox';
import { refreshPending } from './syncStatus';
import { currentUnlockToken } from './vault';

export interface UnsentItem {
  kind: 'note' | 'journal';
  id: string;
  /** Empty when the note has neither a title nor text to name it by. */
  title: string;
  /** Null when there is no text of the person's own here, or it is locked and the vault is closed. */
  text: string | null;
  hidden: boolean;
  queuedAt: string;
  refused?: Refusal;
}

const FLUSH_BEFORE_LEAVING_MS = 10_000;

function firstLine(body: string): string {
  const line = body.split('\n').find((l) => l.trim()) ?? '';
  return line.replace(/^[#>\-*\s]+(\[[ xX]\]\s*)?/, '').trim().slice(0, 80);
}

export async function listUnsent(): Promise<UnsentItem[]> {
  const open = currentUnlockToken() !== null;
  const items: UnsentItem[] = (await pendingWrites()).map((e) => {
    const hidden = !!e.locked && !open;
    const aside = (e.earlier ?? []).filter((step) => step.aside && !step.collab).map((step) => step.payload.body);
    const text = e.collab || hidden ? null : [...aside, e.payload.body].join('\n\n');
    return {
      kind: 'note', id: e.id, title: e.payload.title.trim() || firstLine(text ?? ''), text, hidden,
      queuedAt: e.queuedAt, refused: e.refused,
    };
  });
  for (const e of await pendingJournalWrites()) {
    const hidden = !!e.locked && !open;
    items.push({
      kind: 'journal', id: e.date, title: e.date, text: hidden || e.patch.body === undefined ? null : [...(e.earlier ?? []).map((step) => step.body), e.patch.body].join('\n\n'), hidden,
      queuedAt: e.queuedAt, refused: e.refused,
    });
  }
  return items.sort((a, b) => Number(!!b.refused) - Number(!!a.refused) || a.queuedAt.localeCompare(b.queuedAt));
}

export async function discardUnsent(kind: UnsentItem['kind'], id: string): Promise<void> {
  await (kind === 'note' ? removeWrite(id) : removeJournalWrite(id));
  await refreshPending();
}

export async function retryUnsent(kind: UnsentItem['kind'], id: string): Promise<void> {
  await (kind === 'note' ? retryWrite(id) : retryJournalWrite(id));
  await (kind === 'note' ? flushOutbox() : flushJournalOutbox());
  await refreshPending();
}

export async function sendBeforeLeaving(): Promise<UnsentItem[]> {
  const waiting = await listUnsent().catch(() => []);
  if (waiting.some((i) => !i.refused)) {
    const send = flushOutbox().then(() => flushJournalOutbox()).catch(() => undefined);
    await Promise.race([send, new Promise((r) => setTimeout(r, FLUSH_BEFORE_LEAVING_MS))]);
  }
  return listUnsent().catch(() => []);
}

export function unsentAsMarkdown(items: UnsentItem[], untitled: string): string {
  return items
    .filter((i) => i.text !== null)
    .map((i) => `# ${i.title || untitled}\n\n${i.text!.trim()}\n`)
    .join('\n---\n\n');
}

export function downloadUnsent(items: UnsentItem[], untitled: string): void {
  const blob = new Blob([unsentAsMarkdown(items, untitled)], { type: 'text/markdown;charset=utf-8' });
  const a = document.createElement('a');
  a.href = URL.createObjectURL(blob);
  a.download = 'papyra-unsent-edits.md';
  a.click();
  setTimeout(() => URL.revokeObjectURL(a.href), 1000);
}
