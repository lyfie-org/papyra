import { useEffect, useId, useLayoutEffect, useRef, useState } from 'react';
import { createPortal } from 'react-dom';
import type { LexicalEditor } from 'lexical';
import { useDueCommand } from '../hooks/useDueCommand';
import { dueExact } from '../lib/dueText';
import type { Day } from '../lib/journalDay';
import { useT } from '../i18n/store';
import './DueMenu.css';

const EDGE = 8;
const NAMES = { today: 'todo.due.today', tomorrow: 'todo.due.tomorrow', nextWeek: 'todo.due.nextWeek' } as const;

function caretRect(editor: LexicalEditor, nodeKey: string): DOMRect | null {
  const selection = window.getSelection();
  if (selection && selection.rangeCount > 0) {
    const rect = selection.getRangeAt(0).getBoundingClientRect?.();
    if (rect && rect.height > 0) return rect;
  }
  return editor.getElementByKey(nodeKey)?.getBoundingClientRect() ?? null;
}

export default function DueMenu({ editor, today }: { editor: LexicalEditor | null; today: Day }) {
  const t = useT();
  const { state, pick, hover } = useDueCommand(editor, today);
  const ref = useRef<HTMLDivElement | null>(null);
  const [pos, setPos] = useState<{ top: number; left: number } | null>(null);
  const id = useId();
  const open = state !== null;
  const activeId = state && state.choices.length > 0 ? `${id}-${state.active}` : null;

  useLayoutEffect(() => {
    if (!state || !editor) return;
    const place = () => {
      const caret = caretRect(editor, state.command.nodeKey);
      const menu = ref.current;
      if (!caret || !menu) return;
      const below = caret.bottom + 6;
      const above = caret.top - 6 - menu.offsetHeight;
      const top = below + menu.offsetHeight <= window.innerHeight - EDGE || above < EDGE ? below : above;
      const left = Math.min(Math.max(EDGE, caret.left), window.innerWidth - EDGE - menu.offsetWidth);
      setPos({ top, left: Math.max(EDGE, left) });
    };
    place();
    window.addEventListener('resize', place);
    window.addEventListener('scroll', place, true);
    return () => {
      window.removeEventListener('resize', place);
      window.removeEventListener('scroll', place, true);
    };
  }, [editor, state]);

  useEffect(() => {
    const root = open ? editor?.getRootElement() : null;
    if (!root) return;
    root.setAttribute('aria-controls', id);
    if (activeId) root.setAttribute('aria-activedescendant', activeId);
    else root.removeAttribute('aria-activedescendant');
    return () => {
      root.removeAttribute('aria-controls');
      root.removeAttribute('aria-activedescendant');
    };
  }, [editor, open, activeId, id]);

  if (!state) return null;

  return createPortal(
    <div
      ref={ref}
      className="due-menu"
      style={pos ? { top: pos.top, left: pos.left } : { top: 0, left: 0, visibility: 'hidden' }}
      onPointerDown={(e) => { e.preventDefault(); e.stopPropagation(); }}
      onMouseDown={(e) => { e.preventDefault(); e.stopPropagation(); }}
      onClick={(e) => e.stopPropagation()}
    >
      <div id={id} role="listbox" aria-label={t('todo.command.label')} className="due-menu__list">
        {state.choices.map((choice, index) => (
          <div
            key={choice.kind}
            id={`${id}-${index}`}
            role="option"
            aria-selected={index === state.active}
            className={`due-menu__option${index === state.active ? ' is-active' : ''}`}
            onPointerMove={() => hover(index)}
            onClick={() => pick(index)}
          >
            {choice.kind !== 'typed' && <span>{t(NAMES[choice.kind])}</span>}
            <span className="due-menu__when">{dueExact(choice.date, choice.time)}</span>
          </div>
        ))}
      </div>
      <p className={`due-menu__hint${state.choices.length === 0 ? ' is-error' : ''}`} role="status">
        {t(state.choices.length === 0 ? 'todo.due.unclear' : 'todo.command.hint')}
      </p>
    </div>,
    document.body,
  );
}
