import {
  $getRoot, $getSelection, $isElementNode, $isRangeSelection, $isTextNode,
  type ElementNode, type LexicalEditor, type LexicalNode,
} from 'lexical';

export interface CaretPlace { text: string; index: number; offset: number }

function $blocks(): ElementNode[] {
  const found: ElementNode[] = [];
  const visit = (node: LexicalNode) => {
    if (!$isElementNode(node)) return;
    const children = node.getChildren();
    if (!children.some((c) => $isElementNode(c) && !c.isInline())) { found.push(node); return; }
    children.forEach(visit);
  };
  $getRoot().getChildren().forEach(visit);
  return found;
}

export function rememberCaret(editor: LexicalEditor | null | undefined): CaretPlace | null {
  const root = editor?.getRootElement();
  if (!editor || !root || !root.contains(document.activeElement)) return null;
  return editor.getEditorState().read(() => {
    const selection = $getSelection();
    if (!$isRangeSelection(selection)) return null;
    const { anchor } = selection;
    const node = anchor.getNode();
    const blocks = $blocks();
    const index = blocks.findIndex((b) => b.is(node) || b.isParentOf(node));
    if (index < 0) return null;
    let offset = anchor.type === 'text' ? anchor.offset : 0;
    for (const text of blocks[index].getAllTextNodes()) {
      if (text.is(node)) break;
      offset += text.getTextContentSize();
    }
    return { text: blocks[index].getTextContent(), index, offset };
  });
}

export function restoreCaret(editor: LexicalEditor | null | undefined, place: CaretPlace): void {
  if (!editor) return;
  editor.update(() => {
    const blocks = $blocks();
    if (blocks.length === 0) return;
    const same = blocks
      .map((block, index) => ({ block, away: Math.abs(index - place.index) }))
      .filter(({ block }) => block.getTextContent() === place.text)
      .sort((a, b) => a.away - b.away)[0]?.block;
    const block = same ?? blocks[Math.min(place.index, blocks.length - 1)];
    let left = place.offset;
    for (const text of block.getAllTextNodes()) {
      const size = text.getTextContentSize();
      if ($isTextNode(text) && left <= size) { text.select(left, left); return; }
      left -= size;
    }
    block.selectEnd();
  }, { discrete: true });
  editor.getRootElement()?.focus({ preventScroll: true });
}
