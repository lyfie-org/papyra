import {
  $createParagraphNode, $getRoot, $getSelection, $isElementNode, $isRangeSelection, $isRootNode, PASTE_COMMAND,
  type LexicalEditor, type LexicalNode, type PointType, type RangeSelection,
} from 'lexical';

function $atTopOfWriting(selection: RangeSelection): boolean {
  if (!selection.isCollapsed() || selection.anchor.offset !== 0) return false;
  for (let node: LexicalNode | null = selection.anchor.getNode(); node && !$isRootNode(node); node = node.getParent()) {
    if (node.getPreviousSibling()) return false;
  }
  return $getRoot().getChildrenSize() > 1 || $getRoot().getTextContent().trim() !== '';
}

function $textBeside(point: PointType, side: 'before' | 'after'): string {
  const node = point.getNode();
  if ($isElementNode(node)) {
    return node.getChildAtIndex(side === 'before' ? point.offset - 1 : point.offset)?.getTextContent() ?? '';
  }
  const own = side === 'before' ? node.getTextContent().slice(0, point.offset) : node.getTextContent().slice(point.offset);
  return own || ((side === 'before' ? node.getPreviousSibling() : node.getNextSibling())?.getTextContent() ?? '');
}

function $caret() {
  let selection = $getSelection();
  if ($isRangeSelection(selection) && !$atTopOfWriting(selection)) return selection;
  const last = $getRoot().getLastChild();
  if (!$isElementNode(last)) $getRoot().append($createParagraphNode());
  $getRoot().selectEnd();
  selection = $getSelection();
  return $isRangeSelection(selection) ? selection : null;
}

export function insertSpoken(editor: LexicalEditor, text: string): void {
  const words = text.trim();
  if (!words || !editor.isEditable()) return;
  editor.update(() => {
    const selection = $caret();
    if (!selection) return;
    const [start, end] = selection.isBackward() ? [selection.focus, selection.anchor] : [selection.anchor, selection.focus];
    const before = $textBeside(start, 'before');
    const after = $textBeside(end, 'after');
    const lead = before && !/\s$/.test(before) ? ' ' : '';
    const tail = after && !/^[\s.,;:!?)\]]/.test(after) ? ' ' : '';
    selection.insertText(`${lead}${words}${tail}`);
  }, { discrete: true });
}

export function embedRecording(editor: LexicalEditor, file: File): void {
  editor.update(() => { $caret(); }, { discrete: true });
  const clipboardData = { files: [file], items: [], types: ['Files'], getData: () => '' };
  const handled = editor.dispatchCommand(PASTE_COMMAND, {
    clipboardData, preventDefault: () => {}, stopPropagation: () => {},
  } as unknown as ClipboardEvent);
  if (!handled) throw new Error('the editor did not take the recording');
}
