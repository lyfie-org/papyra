import { useMemo, useState } from 'react';
import { Link } from 'react-router-dom';
import { CalendarCheck } from 'lucide-react';
import type { Note } from '../types/note';
import { parseChecklistLines, setDueOnLine, setItemMark, type ChecklistLine } from '../lib/checklist';
import { DUE_LENSES, dueLens, type DueLens as Lens } from '../lib/dueDate';
import { useTodoToday } from '../hooks/useTodoToday';
import { useTodoWrite } from '../hooks/useTodoWrite';
import { useToast } from '../lib/toastContext';
import { useT, type MessageKey } from '../i18n/store';
import { InlineMarkdown } from './MarkdownPreview';
import DueChip from './DueChip';
import EmptyState from './EmptyState';
import './DueLens.css';

interface Row {
  key: string;
  note: Note;
  item: ChecklistLine & { due: string };
}

const HEADINGS: Record<Lens, MessageKey> = {
  overdue: 'todo.lens.overdue',
  today: 'todo.lens.today',
  week: 'todo.lens.week',
  later: 'todo.lens.later',
};

function compareRows(a: Row, b: Row): number {
  return a.item.due.localeCompare(b.item.due)
    || (a.item.dueTime === null || a.item.dueTime === undefined ? 1 : 0) - (b.item.dueTime === null || b.item.dueTime === undefined ? 1 : 0)
    || (a.item.dueTime ?? '').localeCompare(b.item.dueTime ?? '')
    || a.note.title.localeCompare(b.note.title)
    || a.item.line - b.item.line;
}

export default function DueLens({ notes }: { notes: readonly Note[] }) {
  const t = useT();
  const today = useTodoToday();
  const write = useTodoWrite();
  const { toast } = useToast();
  const [choice, setChoice] = useState<ReadonlyMap<string, boolean>>(new Map());

  const rows = useMemo(() => {
    const out: Row[] = [];
    for (const note of notes) {
      if (note.kind !== 'todo' || note.trashed || note.archived || note.secure) continue;
      for (const item of parseChecklistLines(note.body)) {
        if (!item.due) continue;
        const key = `${note.id}:${item.line}`;
        const checked = choice.get(key) ?? item.checked;
        if (checked && !choice.has(key)) continue;
        out.push({ key, note, item: { ...item, checked } as Row['item'] });
      }
    }
    return out.sort(compareRows);
  }, [notes, choice]);

  const groups = DUE_LENSES.map((lens) => ({ lens, rows: rows.filter((r) => dueLens(r.item.due, today) === lens) }))
    .filter((g) => g.rows.length > 0);

  async function save(note: Note, body: string) {
    try {
      await write(note, body);
    } catch {
      toast(t('todo.lens.error'));
    }
  }

  function tick(row: Row) {
    const lines = row.note.body.split('\n');
    const next = !row.item.checked;
    lines[row.item.line] = setItemMark(lines[row.item.line], next);
    setChoice((m) => new Map(m).set(row.key, next));
    void save(row.note, lines.join('\n'));
  }

  if (groups.length === 0) {
    return (
      <EmptyState
        icon={CalendarCheck}
        title={t('todo.lens.empty.title')}
        body={t('todo.lens.empty.body')}
        hint={t('todo.lens.empty.hint')}
      />
    );
  }

  return (
    <div className="due-lens">
      {groups.map(({ lens, rows: list }) => (
        <section key={lens} className={`due-lens__group due-lens__group--${lens}`} aria-labelledby={`due-lens-${lens}`}>
          <h2 id={`due-lens-${lens}`} className="due-lens__head">
            {t(HEADINGS[lens])} <span className="due-lens__count">{list.length}</span>
          </h2>
          <ul className="due-lens__list">
            {list.map((row) => (
              <li key={row.key} className={`due-lens__row${row.item.checked ? ' is-done' : ''}`}>
                <button
                  type="button"
                  role="checkbox"
                  aria-checked={row.item.checked}
                  aria-labelledby={`due-lens-text-${row.key}`}
                  className="due-lens__check"
                  onClick={() => tick(row)}
                >
                  <span aria-hidden="true">{row.item.checked ? '✓' : ''}</span>
                </button>
                <span className="due-lens__text" id={`due-lens-text-${row.key}`}>{row.item.text ? <InlineMarkdown text={row.item.text} /> : '—'}</span>
                <Link to={`/note/${encodeURIComponent(row.note.id)}`} className="due-lens__list-link">
                  {row.note.title.trim() || t('todo.lens.untitled')}
                </Link>
                <DueChip
                  due={row.item.due}
                  dueTime={row.item.dueTime ?? null}
                  today={today}
                  item={row.item.text || '—'}
                  onChange={(due, time) => void save(row.note, setDueOnLine(row.note.body, row.item.line, due, time))}
                />
              </li>
            ))}
          </ul>
        </section>
      ))}
    </div>
  );
}
