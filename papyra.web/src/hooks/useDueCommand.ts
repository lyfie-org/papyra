import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import {
  $getSelection, $isRangeSelection, BLUR_COMMAND, COMMAND_PRIORITY_CRITICAL, COMMAND_PRIORITY_LOW,
  INSERT_PARAGRAPH_COMMAND, KEY_ARROW_DOWN_COMMAND, KEY_ARROW_UP_COMMAND, KEY_ENTER_COMMAND, KEY_ESCAPE_COMMAND,
  KEY_TAB_COMMAND, type CommandListenerPriority, type LexicalCommand, type LexicalEditor,
} from 'lexical';
import { $applyDue, $readDueCommand, type DueCommand } from '../lib/dueCommand';
import { parseDueInput } from '../lib/dueDate';
import { addDays, type Day } from '../lib/journalDay';

export interface DueChoice {
  kind: 'today' | 'tomorrow' | 'nextWeek' | 'typed';
  date: Day;
  time: string | null;
}

export interface DueCommandState {
  command: DueCommand;
  choices: DueChoice[];
  active: number;
}

export function dueChoices(phrase: string, today: Day): DueChoice[] {
  if (!phrase) {
    return [
      { kind: 'tomorrow', date: addDays(today, 1), time: null },
      { kind: 'today', date: today, time: null },
      { kind: 'nextWeek', date: addDays(today, 7), time: null },
    ];
  }
  const parsed = parseDueInput(phrase, today);
  return parsed?.date ? [{ kind: 'typed', date: parsed.date, time: parsed.time }] : [];
}

export function useDueCommand(editor: LexicalEditor | null, today: Day) {
  const [state, setState] = useState<DueCommandState | null>(null);
  const current = useRef<DueCommandState | null>(null);
  const dismissed = useRef<string | null>(null);

  const show = useCallback((next: DueCommandState | null) => {
    current.current = next;
    setState(next);
  }, []);

  const $choose = useCallback((index: number): boolean => {
    const at = current.current;
    const choice = at?.choices[index];
    if (!at || !choice) return false;
    show(null);
    return $applyDue(at.command, choice.date, choice.time);
  }, [show]);

  useEffect(() => {
    if (!editor) return;

    const read = (typed: boolean) => {
      const command = editor.getEditorState().read($readDueCommand);
      if (!command) {
        dismissed.current = null;
        if (current.current) show(null);
        return;
      }
      const id = `${command.nodeKey}:${command.start}`;
      if (dismissed.current === id || !editor.isEditable()) return;
      const was = current.current;
      if (!was && !typed) return;
      const same = was && was.command.nodeKey === command.nodeKey && was.command.start === command.start && was.command.phrase === command.phrase;
      show({ command, choices: dueChoices(command.phrase, today), active: same ? was.active : 0 });
    };

    const accept = (event: KeyboardEvent | null): boolean => {
      const at = current.current;
      if (!at || !$choose(at.active)) return false;
      event?.preventDefault();
      return true;
    };

    const move = (step: number) => (event: KeyboardEvent | null): boolean => {
      const at = current.current;
      if (!at || at.choices.length < 2) return false;
      event?.preventDefault();
      show({ ...at, active: (at.active + step + at.choices.length) % at.choices.length });
      return true;
    };

    const on = <T,>(command: LexicalCommand<T>, run: (payload: T) => boolean, priority: CommandListenerPriority = COMMAND_PRIORITY_CRITICAL) =>
      editor.registerCommand(command, run, priority);

    const offs = [
      editor.registerUpdateListener(({ dirtyElements, dirtyLeaves, editorState }) => {
        const collapsed = editorState.read(() => {
          const selection = $getSelection();
          return $isRangeSelection(selection) && selection.isCollapsed();
        });
        if (collapsed) read(dirtyElements.size > 0 || dirtyLeaves.size > 0);
        else if (current.current) show(null);
      }),
      on(KEY_ENTER_COMMAND, (event) => accept(event)),
      on(KEY_TAB_COMMAND, (event) => !event.shiftKey && accept(event)),
      on(INSERT_PARAGRAPH_COMMAND, () => accept(null)),
      on(KEY_ARROW_DOWN_COMMAND, move(1)),
      on(KEY_ARROW_UP_COMMAND, move(-1)),
      on(KEY_ESCAPE_COMMAND, (event) => {
        const at = current.current;
        if (!at) return false;
        dismissed.current = `${at.command.nodeKey}:${at.command.start}`;
        show(null);
        event.preventDefault();
        return true;
      }),
      on(BLUR_COMMAND, () => { if (current.current) show(null); return false; }, COMMAND_PRIORITY_LOW),
    ];
    return () => {
      for (const off of offs) off();
      show(null);
    };
  }, [editor, today, show, $choose]);

  const pick = useCallback((index: number) => {
    editor?.update(() => { $choose(index); }, { discrete: true });
  }, [editor, $choose]);

  const hover = useCallback((index: number) => {
    const at = current.current;
    if (at && at.active !== index) show({ ...at, active: index });
  }, [show]);

  return useMemo(() => ({ state, pick, hover }), [state, pick, hover]);
}
