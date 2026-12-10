// @vitest-environment jsdom
import { describe, expect, it } from 'vitest';
import {
  $createParagraphNode, $createTextNode, $getRoot, createEditor, ElementNode, KEY_ENTER_COMMAND, type LexicalEditor,
} from 'lexical';
import { registerDueShortcut } from './useDueShortcut';

const TODAY = '2026-11-20';

class CheckList extends ElementNode {
  static getType() { return 'test-checklist'; }
  static clone(node: CheckList) { return new CheckList(node.__key); }
  createDOM() { return document.createElement('ul'); }
  updateDOM() { return false; }
  getListType() { return 'check'; }
}

class BulletList extends ElementNode {
  static getType() { return 'test-bullets'; }
  static clone(node: BulletList) { return new BulletList(node.__key); }
  createDOM() { return document.createElement('ul'); }
  updateDOM() { return false; }
  getListType() { return 'bullet'; }
}

function editorWith(text: string, where: 'check' | 'bullet' | 'paragraph', caret?: number): LexicalEditor {
  const editor = createEditor({ nodes: [CheckList, BulletList], onError: (e) => { throw e; } });
  editor.setRootElement(document.createElement('div'));
  registerDueShortcut(editor, TODAY);
  editor.update(() => {
    const node = $createTextNode(text);
    if (where === 'paragraph') {
      $getRoot().append($createParagraphNode().append(node));
    } else {
      $getRoot().append((where === 'check' ? new CheckList() : new BulletList()).append(node));
    }
    const at = caret ?? text.length;
    node.select(at, at);
  }, { discrete: true });
  return editor;
}

const textOf = (editor: LexicalEditor) => editor.getEditorState().read(() => $getRoot().getTextContent());

describe('the /due shortcut', () => {
  it('turns "/due " on a checklist item into tomorrow’s date', () => {
    expect(textOf(editorWith('buy milk /due ', 'check'))).toBe('buy milk 📅 2026-11-21 ');
  });

  it('does the same on Enter, without starting a new line', () => {
    const editor = editorWith('buy milk /due', 'check');
    editor.update(() => { editor.dispatchCommand(KEY_ENTER_COMMAND, null); }, { discrete: true });
    expect(textOf(editor)).toBe('buy milk 📅 2026-11-21');
  });

  it('works when the item holds nothing else yet', () => {
    expect(textOf(editorWith('/due ', 'check'))).toBe('📅 2026-11-21 ');
  });

  it('keeps what follows the caret', () => {
    expect(textOf(editorWith('buy /due milk', 'check', 'buy /due '.length))).toBe('buy 📅 2026-11-21 milk');
  });

  it.each([
    ['an ordinary paragraph', 'see /due ', 'paragraph' as const],
    ['a bullet list', 'see /due ', 'bullet' as const],
    ['part of a path', 'open docs/due ', 'check' as const],
    ['a longer word', 'the /duel ', 'check' as const],
  ])('leaves %s alone', (_name, text, where) => {
    expect(textOf(editorWith(text, where))).toBe(text);
  });

  it('leaves text alone when the caret is somewhere else', () => {
    expect(textOf(editorWith('buy milk /due ', 'check', 3))).toBe('buy milk /due ');
  });
});
