// A to-do's checklist, read the way the server reads it (`Storage/Checklist.cs`) —
// same items, same order, same indices — so a tick names an item both sides agree on.

export interface ChecklistItem {
  /** Place among the list's items; with `text`, how the server finds the item. */
  index: number;
  text: string;
  checked: boolean;
  due?: string | null;
  dueTime?: string | null;
}

export interface ChecklistLine extends ChecklistItem {
  line: number;
  depth: number;
}

/** The block id that means "this note's whole checklist" in `![[Title#^checklist]]`. */
export const CHECKLIST_BLOCK = 'checklist';

const ITEM = /^[ \t]*[-*+][ \t]+\[([ xX])\][ \t]+(\S.*?)[ \t]*$/;
const LINE = /^([ \t]*)[-*+][ \t]+\[([ xX])\][ \t]?(.*?)[ \t]*$/;
const MARK = /^([ \t]*[-*+][ \t]+\[)[ xX](\])/;
const FENCE = /^\s{0,3}(`{3,}|~{3,})/;
// A trailing ` ^id` block anchor is the editor's, not the person's text.
const ANCHOR = /(?<=^|[ \t])\^[A-Za-z0-9][A-Za-z0-9_-]*(?=[ \t]|$)/g;
const DUE = /^(.+?)[ \t]+📅️?[ \t]*(\d{4}-\d{2}-\d{2})(?:[ \t]+⏰️?[ \t]*(\d{2}:\d{2}))?$/u;

function isDate(s: string): boolean {
  const y = Number(s.slice(0, 4));
  const m = Number(s.slice(5, 7));
  const d = Number(s.slice(8, 10));
  if (y < 1 || m < 1 || m > 12 || d < 1) return false;
  const leap = (y % 4 === 0 && y % 100 !== 0) || y % 400 === 0;
  const days = [31, leap ? 29 : 28, 31, 30, 31, 30, 31, 31, 30, 31, 30, 31][m - 1];
  return d <= days;
}

function isTime(s: string): boolean {
  return Number(s.slice(0, 2)) < 24 && Number(s.slice(3, 5)) < 60;
}

export function readItemText(raw: string): { text: string; due: string | null; dueTime: string | null } {
  const clean = raw.replace(ANCHOR, '').replace(/[ \t]{2,}/g, ' ').trim();
  const m = DUE.exec(clean);
  if (!m || !isDate(m[2]) || (m[3] !== undefined && !isTime(m[3]))) return { text: clean, due: null, dueTime: null };
  return { text: m[1].trimEnd(), due: m[2], dueTime: m[3] ?? null };
}

function* itemLines(markdown: string | null | undefined): Generator<{ line: number; raw: string }> {
  if (!markdown) return;
  let open: string | null = null;
  const lines = markdown.replace(/\r\n/g, '\n').split('\n');
  for (let line = 0; line < lines.length; line++) {
    const raw = lines[line];
    const fence = FENCE.exec(raw);
    if (fence) {
      const marker = fence[1];
      if (open === null) open = marker;
      else if (marker[0] === open[0] && marker.length >= open.length) open = null;
      continue;
    }
    if (open !== null) continue;
    yield { line, raw };
  }
}

export function parseChecklist(markdown: string | null | undefined): ChecklistItem[] {
  const items: ChecklistItem[] = [];
  for (const { raw } of itemLines(markdown)) {
    const m = ITEM.exec(raw);
    if (!m) continue;
    const { text, due, dueTime } = readItemText(m[2]);
    items.push({ index: items.length, text, checked: m[1] !== ' ', due, dueTime });
  }
  return items;
}

export function parseChecklistLines(markdown: string | null | undefined): ChecklistLine[] {
  const out: ChecklistLine[] = [];
  for (const { line, raw } of itemLines(markdown)) {
    const m = LINE.exec(raw);
    if (!m) continue;
    const { text, due, dueTime } = readItemText(m[3]);
    out.push({
      index: out.length,
      line,
      depth: Math.floor(m[1].replace(/\t/g, '    ').length / 4),
      text,
      checked: m[2] !== ' ',
      due,
      dueTime,
    });
  }
  return out;
}

export function setItemMark(line: string, checked: boolean): string {
  return line.replace(MARK, (_all, lead: string, close: string) => `${lead}${checked ? 'x' : ' '}${close}`);
}

export function itemLabel(i: { text: string; due?: string | null; dueTime?: string | null }): string {
  return i.due ? `${i.text} 📅 ${i.due}${i.dueTime ? ` ⏰ ${i.dueTime}` : ''}` : i.text;
}

const TOKEN_TAIL = /[ \t]+📅\uFE0F?[ \t]*\d{4}-\d{2}-\d{2}(?:[ \t]+⏰\uFE0F?[ \t]*\d{2}:\d{2})?$/u;
const ANCHOR_TAIL = /[ \t]+\^[A-Za-z0-9][A-Za-z0-9_-]*$/;

export function setItemDue(line: string, due: string | null, time: string | null): string {
  const cr = line.endsWith('\r') ? '\r' : '';
  let body = line.replace(/\r$/, '').replace(/[ \t]+$/, '');
  let anchor = '';
  const a = ANCHOR_TAIL.exec(body);
  if (a) {
    anchor = a[0];
    body = body.slice(0, a.index);
  }
  const t = TOKEN_TAIL.exec(body);
  if (t) body = body.slice(0, t.index);
  const token = due ? ` 📅 ${due}${time ? ` ⏰ ${time}` : ''}` : '';
  return `${body}${token}${anchor}${cr}`;
}

export function setDueOnLine(markdown: string, line: number, due: string | null, time: string | null): string {
  const lines = markdown.split('\n');
  if (line < 0 || line >= lines.length) return markdown;
  lines[line] = setItemDue(lines[line], due, time);
  return lines.join('\n');
}

export interface RemovedLine {
  line: number;
  raw: string;
  before: string | null;
  after: string | null;
}

function nearest(lines: string[], wanted: string, from: number): number {
  let best = -1;
  for (let i = 0; i < lines.length; i++) {
    if (lines[i] === wanted && (best === -1 || Math.abs(i - from) < Math.abs(best - from))) best = i;
  }
  return best;
}

export function removeLine(markdown: string, line: number, raw: string): { body: string; removed: RemovedLine } | null {
  const lines = markdown.split('\n');
  const at = nearest(lines, raw, line);
  if (at === -1) return null;
  const removed: RemovedLine = { line: at, raw, before: lines[at - 1] ?? null, after: lines[at + 1] ?? null };
  lines.splice(at, 1);
  return { body: lines.join('\n'), removed };
}

export function restoreLine(markdown: string, removed: RemovedLine): string {
  if (markdown === '') return removed.raw;
  const lines = markdown.split('\n');
  const before = removed.before === null ? -1 : nearest(lines, removed.before, removed.line - 1);
  const after = removed.after === null ? -1 : nearest(lines, removed.after, removed.line);
  let at = Math.min(removed.line, lines.length);
  if (removed.before === null) at = 0;
  else if (before !== -1) at = before + 1;
  else if (after !== -1) at = after;
  lines.splice(at, 0, removed.raw);
  return lines.join('\n');
}

export function openCount(items: readonly ChecklistItem[]): number {
  return items.reduce((n, i) => n + (i.checked ? 0 : 1), 0);
}
