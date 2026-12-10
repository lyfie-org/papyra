import { useEffect, type RefObject } from 'react';
import { dueLens } from '../lib/dueDate';
import { isDay } from '../lib/journalDay';

interface HighlightRegistry {
  set(name: string, highlight: unknown): void;
  delete(name: string): void;
}

const TOKEN = /📅️?[ \t]*(\d{4}-\d{2}-\d{2})(?:[ \t]+⏰️?[ \t]*\d{2}:\d{2})?[ \t]*$/u;
const NAMES = ['papyra-due', 'papyra-due-today', 'papyra-due-overdue'] as const;

function registry(): HighlightRegistry | null {
  const css = (globalThis as { CSS?: { highlights?: HighlightRegistry } }).CSS;
  return css?.highlights && 'Highlight' in globalThis ? css.highlights : null;
}

export function useDueHighlights(rootRef: RefObject<HTMLElement | null>, today: string) {
  useEffect(() => {
    const root = rootRef.current;
    const reg = registry();
    if (!root || !reg) return;
    const Highlight = (globalThis as unknown as { Highlight: new (...ranges: Range[]) => unknown }).Highlight;
    let frame = 0;

    const paint = () => {
      frame = 0;
      const groups: Record<(typeof NAMES)[number], Range[]> = { 'papyra-due': [], 'papyra-due-today': [], 'papyra-due-overdue': [] };
      const walker = document.createTreeWalker(root, NodeFilter.SHOW_TEXT);
      for (let node = walker.nextNode() as Text | null; node; node = walker.nextNode() as Text | null) {
        const text = node.data;
        if (!text.includes('📅')) continue;
        const item = node.parentElement?.closest('li');
        if (!item) continue;
        const at = text.lastIndexOf('📅');
        const m = TOKEN.exec(text.slice(at));
        if (!m || !isDay(m[1])) continue;
        const done = /checked/.test(item.className) && !/unchecked/.test(item.className);
        const lens = dueLens(m[1], today);
        const range = document.createRange();
        range.setStart(node, at);
        range.setEnd(node, text.length);
        groups[lens === 'overdue' && !done ? 'papyra-due-overdue' : lens === 'today' && !done ? 'papyra-due-today' : 'papyra-due'].push(range);
      }
      for (const name of NAMES) {
        if (groups[name].length > 0) reg.set(name, new Highlight(...groups[name]));
        else reg.delete(name);
      }
    };

    const schedule = () => { if (!frame) frame = requestAnimationFrame(paint); };
    const observer = new MutationObserver(schedule);
    observer.observe(root, { childList: true, characterData: true, subtree: true });
    schedule();
    return () => {
      observer.disconnect();
      if (frame) cancelAnimationFrame(frame);
      for (const name of NAMES) reg.delete(name);
    };
  }, [rootRef, today]);
}
