import { useEffect, useId, useLayoutEffect, useRef, useState, type KeyboardEvent } from 'react';
import { createPortal } from 'react-dom';
import { Calendar, CalendarPlus, CalendarX } from 'lucide-react';
import { addDays, isDay, type Day } from '../lib/journalDay';
import { dueLens, parseDueInput } from '../lib/dueDate';
import { dueExact, dueWhen } from '../lib/dueText';
import { useDialogFocus } from '../hooks/useDialogFocus';
import { useDismiss } from '../hooks/useDismiss';
import { useT } from '../i18n/store';
import './DueChip.css';

interface Props {
  due: Day | null;
  dueTime: string | null;
  today: Day;
  item: string;
  disabled?: boolean;
  onChange: (due: Day | null, time: string | null) => void;
}

const EDGE = 8;

export default function DueChip({ due, dueTime, today, item, disabled, onChange }: Props) {
  const t = useT();
  const [open, setOpen] = useState(false);
  const triggerRef = useRef<HTMLButtonElement | null>(null);
  const lens = due ? dueLens(due, today) : null;
  const overdue = lens === 'overdue';
  const when = due ? dueWhen(due, dueTime, today, t) : '';

  const close = () => {
    setOpen(false);
    triggerRef.current?.focus();
  };

  function apply(nextDue: Day | null, nextTime: string | null) {
    setOpen(false);
    onChange(nextDue, nextTime);
    triggerRef.current?.focus();
  }

  const stop = (e: React.SyntheticEvent) => { e.stopPropagation(); };

  return (
    <>
      {due ? (
        <button
          ref={triggerRef}
          type="button"
          className={`due-chip due-chip--${lens}`}
          disabled={disabled}
          aria-haspopup="dialog"
          aria-expanded={open}
          aria-label={t(overdue ? 'todo.due.chipOverdue' : 'todo.due.chip', { when, item })}
          data-tooltip={dueExact(due, dueTime)}
          onClick={(e) => { e.preventDefault(); e.stopPropagation(); setOpen((v) => !v); }}
        >
          {overdue ? <CalendarX size={12} aria-hidden="true" /> : <Calendar size={12} aria-hidden="true" />}
          <span className="due-chip__text">{overdue ? `${t('todo.due.overdue')} · ${when}` : when}</span>
        </button>
      ) : (
        <button
          ref={triggerRef}
          type="button"
          className="due-add"
          disabled={disabled}
          aria-haspopup="dialog"
          aria-expanded={open}
          aria-label={t('todo.due.add')}
          data-tooltip={t('todo.due.add')}
          onClick={(e) => { e.preventDefault(); e.stopPropagation(); setOpen((v) => !v); }}
        >
          <CalendarPlus size={13} aria-hidden="true" />
        </button>
      )}
      {open && createPortal(
        <DuePopover
          trigger={triggerRef}
          due={due}
          dueTime={dueTime}
          today={today}
          item={item}
          onApply={apply}
          onClose={close}
          onEvent={stop}
        />,
        document.body,
      )}
    </>
  );
}

function DuePopover({ trigger, due, dueTime, today, item, onApply, onClose, onEvent }: {
  trigger: React.RefObject<HTMLButtonElement | null>;
  due: Day | null;
  dueTime: string | null;
  today: Day;
  item: string;
  onApply: (due: Day | null, time: string | null) => void;
  onClose: () => void;
  onEvent: (e: React.SyntheticEvent) => void;
}) {
  const t = useT();
  const ref = useRef<HTMLDivElement | null>(null);
  const inputRef = useRef<HTMLInputElement | null>(null);
  const [pos, setPos] = useState<{ top: number; left: number } | null>(null);
  const [text, setText] = useState('');
  const [date, setDate] = useState<Day | null>(due);
  const [time, setTime] = useState<string | null>(dueTime);
  const ids = useId();

  useDialogFocus(ref);
  useDismiss(ref, true, onClose);

  useLayoutEffect(() => {
    const place = () => {
      const r = trigger.current?.getBoundingClientRect();
      const m = ref.current;
      if (!r || !m) return;
      const below = r.bottom + 4;
      const above = r.top - 4 - m.offsetHeight;
      const top = below + m.offsetHeight <= window.innerHeight - EDGE || above < EDGE
        ? Math.min(below, window.innerHeight - EDGE - m.offsetHeight)
        : above;
      const left = Math.min(Math.max(EDGE, r.left), window.innerWidth - EDGE - m.offsetWidth);
      setPos({ top: Math.max(EDGE, top), left });
    };
    place();
    window.addEventListener('resize', onClose);
    window.addEventListener('scroll', onClose, true);
    return () => {
      window.removeEventListener('resize', onClose);
      window.removeEventListener('scroll', onClose, true);
    };
  }, [trigger, onClose]);

  useEffect(() => {
    if (pos) inputRef.current?.focus();
  }, [pos]);

  const parsed = text.trim() ? parseDueInput(text, today) : null;
  const unclear = text.trim() !== '' && parsed === null;
  const target = parsed ?? (date ? { date, time } : null);

  function set() {
    if (unclear || !target?.date) return;
    onApply(target.date, target.time);
  }

  function onKey(e: KeyboardEvent<HTMLInputElement>) {
    if (e.key !== 'Enter') return;
    e.preventDefault();
    e.stopPropagation();
    set();
  }

  const preview = parsed?.date ? dueWhen(parsed.date, parsed.time, today, t) : null;

  return (
    <div
      ref={ref}
      className="due-pop"
      role="dialog"
      aria-label={t('todo.due.dialog', { item })}
      style={pos ? { top: pos.top, left: pos.left } : { top: 0, left: 0, visibility: 'hidden' }}
      onClick={onEvent}
      onPointerDown={onEvent}
    >
      <label className="due-pop__label" htmlFor={`${ids}-text`}>{t('todo.due.input')}</label>
      <input
        id={`${ids}-text`}
        ref={inputRef}
        className="due-pop__input"
        value={text}
        placeholder={t('todo.due.placeholder')}
        autoComplete="off"
        spellCheck={false}
        aria-describedby={`${ids}-hint`}
        onChange={(e) => setText(e.target.value)}
        onKeyDown={onKey}
      />
      <p id={`${ids}-hint`} className={`due-pop__hint${unclear ? ' is-error' : ''}`} role="status">
        {unclear ? t('todo.due.unclear') : preview ? t('todo.due.preview', { when: preview }) : ' '}
      </p>

      <div className="due-pop__quick">
        <button type="button" className="due-pop__quick-btn" onClick={() => onApply(today, null)}>{t('todo.due.today')}</button>
        <button type="button" className="due-pop__quick-btn" onClick={() => onApply(addDays(today, 1), null)}>{t('todo.due.tomorrow')}</button>
        <button type="button" className="due-pop__quick-btn" onClick={() => onApply(addDays(today, 7), null)}>{t('todo.due.nextWeek')}</button>
      </div>

      <div className="due-pop__pickers">
        <label className="due-pop__field">
          <span>{t('todo.due.date')}</span>
          <input
            type="date"
            value={date ?? ''}
            onChange={(e) => { setText(''); setDate(isDay(e.target.value) ? e.target.value : null); }}
          />
        </label>
        <label className="due-pop__field">
          <span>{t('todo.due.time')}</span>
          <input
            type="time"
            value={time ?? ''}
            onChange={(e) => { setText(''); setTime(e.target.value || null); }}
          />
        </label>
      </div>

      <div className="due-pop__actions">
        {due && (
          <button type="button" className="due-pop__clear" onClick={() => onApply(null, null)}>{t('todo.due.clear')}</button>
        )}
        <button type="button" className="due-pop__set" disabled={unclear || !target?.date} onClick={set}>{t('todo.due.set')}</button>
      </div>
    </div>
  );
}
