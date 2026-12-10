import { useEffect } from 'react';
import {
  $getSelection, $isRangeSelection, COMMAND_PRIORITY_HIGH, KEY_ENTER_COMMAND, TextNode,
  type LexicalEditor, type LexicalNode,
} from 'lexical';
import { addDays } from '../lib/journalDay';

const TYPED = /(^|\s)\/due$/i;

function inChecklist(node: LexicalNode): boolean {
  for (let at: LexicalNode | null = node; at; at = at.getParent()) {
    const list = at as LexicalNode & { getListType?: () => string };
    if (typeof list.getListType === 'function') return list.getListType() === 'check';
  }
  return false;
}

export function $expandDue(today: string, trailing: string): boolean {
  const selection = $getSelection();
  if (!$isRangeSelection(selection) || !selection.isCollapsed() || selection.anchor.type !== 'text') return false;
  const node = selection.anchor.getNode();
  if (!(node instanceof TextNode) || node.hasFormat('code') || !inChecklist(node)) return false;
  const offset = selection.anchor.offset;
  const before = node.getTextContent().slice(0, offset);
  if (!before.endsWith(trailing)) return false;
  const head = before.slice(0, before.length - trailing.length);
  const typed = TYPED.exec(head);
  if (!typed) return false;
  const start = head.length - typed[0].length + typed[1].length;
  const token = `📅 ${addDays(today, 1)}${trailing}`;
  node.spliceText(start, offset - start, token, true);
  return true;
}

export function registerDueShortcut(editor: LexicalEditor, today: string): () => void {
  const offSpace = editor.registerNodeTransform(TextNode, () => {
    $expandDue(today, ' ');
  });
  const offEnter = editor.registerCommand(
    KEY_ENTER_COMMAND,
    (event) => {
      if (!$expandDue(today, '')) return false;
      event?.preventDefault();
      return true;
    },
    COMMAND_PRIORITY_HIGH,
  );
  return () => { offSpace(); offEnter(); };
}

export function useDueShortcut(editor: LexicalEditor | null, today: string) {
  useEffect(() => (editor ? registerDueShortcut(editor, today) : undefined), [editor, today]);
}
