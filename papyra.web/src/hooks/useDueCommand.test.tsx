// @vitest-environment jsdom
import { act, renderHook } from '@testing-library/react';
import { describe, expect, it } from 'vitest';
import {
  $createLineBreakNode, $createParagraphNode, $createTextNode, $createTextNode as text, $getRoot, createEditor, ElementNode, KEY_ENTER_COMMAND,
  KEY_ESCAPE_COMMAND, KEY_TAB_COMMAND, type LexicalEditor, type LexicalNode, type TextNode,
} from 'lexical';
import { useDueCommand } from './useDueCommand';

const TODAY = '2026-11-20';

class List extends ElementNode {
  static getType() { return 'test-list'; }
  static clone(node: List) { return new List(node.__kind, node.__key); }
  __kind: string;
  constructor(kind = 'check', key?: string) { super(key); this.__kind = kind; }
  createDOM() { return document.createElement('ul'); }
  updateDOM() { return false; }
  getListType() { return this.__kind; }
}

class Item extends ElementNode {
  static getType() { return 'test-item'; }
  static clone(node: Item) { return new Item(node.__key); }
  createDOM() { return document.createElement('li'); }
  updateDOM() { return false; }
}

interface Setup {
  where?: 'check' | 'bullet' | 'paragraph';
  caret?: number;
  nodes?: () => { all: LexicalNode[]; typed: TextNode };
}

function mount(content: string, { where = 'check', caret, nodes }: Setup = {}) {
  const editor = createEditor({ nodes: [List, Item], onError: (e) => { throw e; } });
  const root = document.createElement('div');
  root.contentEditable = 'true';
  editor.setRootElement(root);
  const hook = renderHook(() => useDueCommand(editor, TODAY));
  act(() => {
    editor.update(() => {
      const made = nodes ? nodes() : (() => { const n = $createTextNode(content); return { all: [n as LexicalNode], typed: n }; })();
      if (where === 'paragraph') $getRoot().append($createParagraphNode().append(...made.all));
      else $getRoot().append(new List(where).append(new Item().append(...made.all)));
      const at = caret ?? made.typed.getTextContentSize();
      made.typed.select(at, at);
    }, { discrete: true });
  });
  return { editor, hook };
}

const textOf = (editor: LexicalEditor) => editor.getEditorState().read(() => $getRoot().getTextContent());

function press(editor: LexicalEditor, command: typeof KEY_ENTER_COMMAND | typeof KEY_TAB_COMMAND | typeof KEY_ESCAPE_COMMAND) {
  const event = new KeyboardEvent('keydown', { cancelable: true });
  act(() => { editor.update(() => { editor.dispatchCommand(command, event); }, { discrete: true }); });
  return event;
}

describe('the /due command', () => {
  it.each([
    ['with nothing after it', 'buy milk /due'],
    ['with a space after it', 'buy milk /due '],
    ['typed in capitals', 'buy milk /Due'],
  ])('offers Tomorrow, Today and Next week %s', (_name, typed) => {
    const { hook } = mount(typed);
    expect(hook.result.current.state?.choices.map((c) => c.date)).toEqual(['2026-11-21', '2026-11-20', '2026-11-27']);
  });

  it.each([
    ['fri 9am', '2026-11-27', '09:00'],
    ['today', '2026-11-20', null],
    ['3d', '2026-11-23', null],
    ['dec 24', '2026-12-24', null],
    ['2027-05-14 14:30', '2027-05-14', '14:30'],
  ])('reads "/due %s" as that day', (phrase, date, time) => {
    const { hook } = mount(`call /due ${phrase}`);
    expect(hook.result.current.state?.choices).toEqual([{ kind: 'typed', date, time }]);
  });

  it('writes the date on Enter without starting a new line', () => {
    const { editor, hook } = mount('buy milk /due');
    const event = press(editor, KEY_ENTER_COMMAND);
    expect(event.defaultPrevented).toBe(true);
    expect(textOf(editor)).toBe('buy milk 📅 2026-11-21');
    expect(hook.result.current.state).toBeNull();
  });

  it('writes the typed day and time on Tab', () => {
    const { editor } = mount('call bank /due fri 9am ');
    press(editor, KEY_TAB_COMMAND);
    expect(textOf(editor)).toBe('call bank 📅 2026-11-27 ⏰ 09:00');
  });

  it('writes the chosen one when clicked', () => {
    const { editor, hook } = mount('buy milk /due ');
    act(() => hook.result.current.pick(2));
    expect(textOf(editor)).toBe('buy milk 📅 2026-11-27');
  });

  it('works when the item holds nothing else', () => {
    const { editor } = mount('/due');
    press(editor, KEY_ENTER_COMMAND);
    expect(textOf(editor)).toBe('📅 2026-11-21');
  });

  it('puts the date at the end of the item when typed in the middle', () => {
    const { editor } = mount('buy /due milk', { caret: 'buy /due'.length });
    press(editor, KEY_ENTER_COMMAND);
    expect(textOf(editor)).toBe('buy milk 📅 2026-11-21');
  });

  it.each([
    ['before the command', 'rent 📅 2026-12-30 /due'],
    ['with a time', 'rent 📅 2026-12-30 ⏰ 09:00 /due'],
  ])('replaces a date the item already has, %s', (_name, typed) => {
    const { editor } = mount(typed);
    press(editor, KEY_ENTER_COMMAND);
    expect(textOf(editor)).toBe('rent 📅 2026-11-21');
  });

  it('keeps the block anchor last', () => {
    const { editor } = mount('rent /due ^k3j9x2ab', { caret: 'rent /due'.length });
    press(editor, KEY_ENTER_COMMAND);
    expect(textOf(editor)).toBe('rent 📅 2026-11-21 ^k3j9x2ab');
  });

  it('writes the date outside bold text so the line still ends with it', () => {
    const { editor } = mount('', {
      nodes: () => {
        const plain = text(' /due');
        const bold = text('pay rent').toggleFormat('bold');
        return { all: [bold, plain], typed: plain };
      },
    });
    press(editor, KEY_ENTER_COMMAND);
    editor.getEditorState().read(() => {
      const parts = ($getRoot().getFirstChild() as List).getFirstChild() as Item;
      expect(parts.getTextContent()).toBe('pay rent 📅 2026-11-21');
      expect(parts.getLastChild()!.getTextContent()).toContain('📅');
      expect((parts.getLastChild() as TextNode).hasFormat('bold')).toBe(false);
    });
  });

  it('dates the first line when the item runs over two', () => {
    const { editor } = mount('', {
      nodes: () => {
        const second = text('more detail /due');
        return { all: [text('pay rent'), $createLineBreakNode(), second], typed: second };
      },
    });
    press(editor, KEY_ENTER_COMMAND);
    expect(textOf(editor)).toBe('pay rent 📅 2026-11-21\nmore detail');
  });

  it.each([
    ['an ordinary paragraph', 'see /due', 'paragraph' as const],
    ['a bullet list', 'see /due', 'bullet' as const],
    ['part of a path', 'open docs/due', 'check' as const],
    ['a longer word', 'the /duel', 'check' as const],
    ['a path under it', 'see /due/dates', 'check' as const],
  ])('stays out of %s', (_name, typed, where) => {
    const { editor, hook } = mount(typed, { where });
    expect(hook.result.current.state).toBeNull();
    expect(press(editor, KEY_ENTER_COMMAND).defaultPrevented).toBe(false);
    expect(textOf(editor)).toBe(typed);
  });

  it('says so and leaves Enter alone when the words are not a date', () => {
    const { editor, hook } = mount('buy /due soonish');
    expect(hook.result.current.state?.choices).toEqual([]);
    expect(press(editor, KEY_ENTER_COMMAND).defaultPrevented).toBe(false);
  });

  it('closes on Escape, keeping the text, and the key is used up', () => {
    const { editor, hook } = mount('buy /due');
    expect(press(editor, KEY_ESCAPE_COMMAND).defaultPrevented).toBe(true);
    expect(hook.result.current.state).toBeNull();
    expect(textOf(editor)).toBe('buy /due');
  });

  it('stays closed when the caret is somewhere else', () => {
    const { hook } = mount('buy milk /due', { caret: 3 });
    expect(hook.result.current.state).toBeNull();
  });
});
