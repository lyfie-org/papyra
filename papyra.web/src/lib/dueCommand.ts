import {
  $createTextNode, $getNodeByKey, $getSelection, $isElementNode, $isLineBreakNode, $isRangeSelection, $isTextNode,
  type ElementNode, type LexicalNode,
} from 'lexical';

export interface DueCommand {
  nodeKey: string;
  start: number;
  end: number;
  phrase: string;
}

const COMMAND = /(^|\s)\/due(?:[ \t]+([^/\n]{0,40}?))?[ \t]*$/i;
const TOKEN_TAIL = /(?:^|[ \t]+)📅\uFE0F?[ \t]*\d{4}-\d{2}-\d{2}(?:[ \t]+⏰\uFE0F?[ \t]*\d{2}:\d{2})?$/u;
const ANCHOR_TAIL = /(?:^|[ \t]+)\^[A-Za-z0-9][A-Za-z0-9_-]*$/;

function $checkItem(node: LexicalNode): ElementNode | null {
  for (let at: LexicalNode = node; ;) {
    const parent: ElementNode | null = at.getParent();
    if (!parent) return null;
    const list = parent as ElementNode & { getListType?: () => string };
    if (typeof list.getListType === 'function') return list.getListType() === 'check' && $isElementNode(at) ? at : null;
    at = parent;
  }
}

export function $readDueCommand(): DueCommand | null {
  const selection = $getSelection();
  if (!$isRangeSelection(selection) || !selection.isCollapsed() || selection.anchor.type !== 'text') return null;
  const node = selection.anchor.getNode();
  if (!$isTextNode(node) || node.hasFormat('code') || !$checkItem(node)) return null;
  const end = selection.anchor.offset;
  const match = COMMAND.exec(node.getTextContent().slice(0, end));
  if (!match) return null;
  return { nodeKey: node.getKey(), start: match.index + match[1].length, end, phrase: (match[2] ?? '').trim() };
}

export function $applyDue(command: DueCommand, date: string, time: string | null): boolean {
  const node = $getNodeByKey(command.nodeKey);
  if (!$isTextNode(node)) return false;
  const item = $checkItem(node);
  if (!item) return false;

  const text = node.getTextContent();
  const head = text.slice(0, command.start).replace(/[ \t]+$/, '');
  const tail = text.slice(command.end);
  const atEnd = tail.trim() === '' && node.getNextSibling() === null;
  node.setTextContent(head + (head && tail && !/^\s/.test(tail) ? ' ' : '') + tail);

  const children = item.getChildren();
  const lineBreak = children.findIndex($isLineBreakNode);
  const line = lineBreak === -1 ? children : children.slice(0, lineBreak);
  const last = line[line.length - 1];
  const token = `📅 ${date}${time ? ` ⏰ ${time}` : ''}`;

  let target = last && $isTextNode(last) && last.getType() === 'text' && last.getFormat() === 0 ? last : null;
  let body = '';
  let anchor = '';
  if (target) {
    body = target.getTextContent().replace(/[ \t]+$/, '');
    const found = ANCHOR_TAIL.exec(body);
    if (found) {
      anchor = found[0];
      body = body.slice(0, found.index);
    }
    body = body.replace(TOKEN_TAIL, '');
  }
  const before = (target ?? last)?.getPreviousSibling() ?? null;
  const earlier = target ? before : (last ?? null);
  const spaced = body !== '' || (earlier !== null && !/\s$/.test(earlier.getTextContent()));
  const value = `${body}${spaced ? ' ' : ''}${token}${anchor}`;

  if (target) {
    target.setTextContent(value);
  } else {
    target = $createTextNode(value);
    if (last) last.insertAfter(target);
    else item.append(target);
  }

  if (atEnd) {
    const at = value.length - anchor.length;
    target.select(at, at);
  } else {
    const at = Math.min(head.length, node.getTextContentSize());
    node.select(at, at);
  }
  return true;
}
