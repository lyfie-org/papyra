import { describe, expect, it, vi } from 'vitest';
import {
  $createParagraphNode, $createTextNode, $getRoot, COMMAND_PRIORITY_HIGH, PASTE_COMMAND, createEditor, type ElementNode,
} from 'lexical';
import { embedRecording, insertSpoken } from './editorVoice';

function editorWith(...lines: string[]) {
  const editor = createEditor({ onError: (e) => { throw e; } });
  editor.update(() => {
    for (const line of lines) {
      const p = $createParagraphNode();
      if (line) p.append($createTextNode(line));
      $getRoot().append(p);
    }
  }, { discrete: true });
  return editor;
}

const text = (editor: ReturnType<typeof createEditor>) =>
  editor.getEditorState().read(() => $getRoot().getChildren().map((n) => n.getTextContent()));

describe('insertSpoken', () => {
  it('adds what was said at the end, with a space between phrases', () => {
    const editor = editorWith('Walked home.');
    insertSpoken(editor, 'It rained.');
    insertSpoken(editor, ' Then it stopped. ');
    expect(text(editor)).toEqual(['Walked home. It rained. Then it stopped.']);
  });

  it('starts an empty page without a leading space', () => {
    const editor = editorWith();
    insertSpoken(editor, 'Hello');
    expect(text(editor)).toEqual(['Hello']);
  });

  it('adds at the end when the cursor was never moved from the top', () => {
    const editor = editorWith('Typed first.');
    editor.update(() => { $getRoot().selectStart(); }, { discrete: true });
    insertSpoken(editor, 'Then this.');
    expect(text(editor)).toEqual(['Typed first. Then this.']);
  });

  it('keeps words apart when the cursor sits between two of them', () => {
    const editor = editorWith('Hello world');
    editor.update(() => { $getRoot().getAllTextNodes()[0].select(6, 6); }, { discrete: true });
    insertSpoken(editor, 'there');
    expect(text(editor)).toEqual(['Hello there world']);
  });

  it('adds the space when the cursor rests on the paragraph rather than in its text', () => {
    const editor = editorWith('American.');
    editor.update(() => { $getRoot().getFirstChildOrThrow<ElementNode>().select(1, 1); }, { discrete: true });
    insertSpoken(editor, 'And so');
    expect(text(editor)).toEqual(['American. And so']);
  });

  it('writes nothing when nothing was heard, or the page can’t be edited', () => {
    const editor = editorWith('Kept');
    insertSpoken(editor, '   ');
    editor.setEditable(false);
    insertSpoken(editor, 'No');
    expect(text(editor)).toEqual(['Kept']);
  });
});

describe('embedRecording', () => {
  it('hands the file to the editor the way a pasted file arrives', () => {
    const editor = editorWith('Note');
    const taken = vi.fn<(files: unknown) => boolean>(() => true);
    editor.registerCommand(PASTE_COMMAND, (event) => taken((event as ClipboardEvent).clipboardData?.files), COMMAND_PRIORITY_HIGH);
    const file = new File(['x'], 'voice.wav', { type: 'audio/wav' });
    embedRecording(editor, file);
    expect(taken).toHaveBeenCalledWith([file]);
  });

  it('says so when nothing takes it, so the recording is kept for another try', () => {
    expect(() => embedRecording(editorWith('Note'), new File(['x'], 'v.wav'))).toThrow();
  });
});
