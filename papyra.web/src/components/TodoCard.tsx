import { memo, useId, useState, type CSSProperties } from 'react';
import { Link, useNavigate } from 'react-router-dom';
import { useQueryClient } from '@tanstack/react-query';
import { Pin, Plus, X } from 'lucide-react';
import type { Note } from '../types/note';
import { putNote } from '../lib/notesApi';
import { patchNoteInCache } from '../lib/notesCache';
import { useTrashNote } from '../hooks/useTrashNote';
import CardMenu from './CardMenu';
import ShareDialog from './ShareDialog';
import { InlineMarkdown } from './MarkdownPreview';
import { tintInkClass } from '../lib/noteColors';
import { useResolvedTheme } from '../hooks/useTheme';
import { parseChecklistLines, removeLine, restoreLine, setDueOnLine, setItemMark } from '../lib/checklist';
import { setAskBeforeRemoving, useAskBeforeRemoving } from '../hooks/useAskBeforeRemoving';
import { useConfirm } from '../lib/confirmContext';
import { useToast } from '../lib/toastContext';
import { useT } from '../i18n/store';
import { useTodoToday } from '../hooks/useTodoToday';
import DueChip from './DueChip';

function stop(e: React.MouseEvent) { e.preventDefault(); e.stopPropagation(); }

const UNDO_MS = 10_000;

// A todo note rendered as an interactive checklist. Toggling an item rewrites the
// `- [ ]`/`- [x]` marker in the body and PUTs the whole note (kind preserved).
function TodoCard({ note }: { note: Note }) {
  const queryClient = useQueryClient();
  const [draft, setDraft] = useState('');
  const [shareOpen, setShareOpen] = useState(false);
  const trashNote = useTrashNote();
  const navigate = useNavigate();
  const idBase = useId();
  const today = useTodoToday();
  const t = useT();
  const confirm = useConfirm();
  const { toast } = useToast();
  const askFirst = useAskBeforeRemoving();
  const lines = note.body.split('\n');
  const items = parseChecklistLines(note.body);
  const done = items.filter(i => i.checked).length;

  const title = note.title.trim() || 'Untitled';
  const style = note.color ? ({ '--note-tint': note.color } as CSSProperties) : undefined;
  const theme = useResolvedTheme();
  const className = `note-card todo-card${note.color ? ` note-card--colored${tintInkClass(note.color, theme)}` : ''}`;

  async function putBody(body: string) {
    // Ticking a checkbox is the most likely thing to happen away from a network
    // (shopping list in a basement supermarket), so it goes through the outbox.
    await putNote(note.id, {
      title: note.title, tags: note.tags, color: note.color,
      pinned: note.pinned, archived: note.archived, kind: 'todo', body,
    }, note.updated);
    await queryClient.invalidateQueries({ queryKey: ['notes'] });
  }

  // The list as it is now, which may have moved on since this render (a question
  // was open, or an Undo comes seconds later).
  function latest(): Note {
    return queryClient.getQueryData<Note[]>(['notes'])?.find((n) => n.id === note.id) ?? note;
  }

  async function rewrite(change: (current: string) => string | null) {
    const now = latest();
    const body = change(now.body);
    if (body === null) return;
    await putNote(now.id, {
      title: now.title, tags: now.tags, color: now.color,
      pinned: now.pinned, archived: now.archived, kind: 'todo', body,
    }, now.updated);
    await queryClient.invalidateQueries({ queryKey: ['notes'] });
  }

  function setDue(line: number, due: string | null, time: string | null) {
    void putBody(setDueOnLine(note.body, line, due, time));
  }

  function toggle(line: number) {
    const item = items.find(i => i.line === line);
    if (!item) return;
    const next = [...lines];
    next[line] = setItemMark(lines[line], !item.checked);
    void putBody(next.join('\n'));
  }

  // Remove one item's line (children it had simply move up a level). Asked first
  // unless the person turned that off, and always undoable for a while.
  async function removeItem(line: number, text: string) {
    const raw = lines[line];
    const item = text || t('todo.remove.empty');
    if (askFirst && !(await confirm({
      title: t('todo.remove.title'),
      body: t('todo.remove.body', { item }),
      confirmLabel: t('todo.remove.confirm'),
      destructive: true,
      remember: { label: t('todo.remove.dontAsk'), onRemember: () => setAskBeforeRemoving(false) },
    }))) return;

    const result = removeLine(latest().body, line, raw);
    if (!result) return;
    const done = rewrite(() => result.body);
    toast(t('todo.remove.done', { item }), {
      label: t('todo.remove.undo'),
      onClick: () => void done.then(() => rewrite((current) => restoreLine(current, result.removed))),
    }, UNDO_MS);
    await done;
  }

  async function togglePin() {
    const pinned = !note.pinned;
    patchNoteInCache(queryClient, note.id, { pinned });
    await putNote(note.id, {
      title: note.title, tags: note.tags, color: note.color,
      pinned, archived: note.archived, kind: 'todo', body: note.body,
    }, note.updated);
    queryClient.invalidateQueries({ queryKey: ['notes'] });
  }

  // The whole card opens the list, like a note card — except the things on it
  // that do something themselves (a checkbox, the add field, the action rail).
  function openFromCard(e: React.MouseEvent) {
    if (e.defaultPrevented) return;
    if ((e.target as Element).closest('button, input, textarea, a, [role="menu"]')) return;
    if (window.getSelection()?.toString()) return; // selecting text isn't a click
    navigate(`/note/${encodeURIComponent(note.id)}`);
  }

  async function archive() {
    patchNoteInCache(queryClient, note.id, { archived: true });
    await putNote(note.id, {
      title: note.title, tags: note.tags, color: note.color,
      pinned: note.pinned, archived: true, kind: 'todo', body: note.body,
    }, note.updated);
    queryClient.invalidateQueries({ queryKey: ['notes'] });
  }

  function addItem() {
    const text = draft.trim();
    if (!text) return;
    const body = note.body.trim() ? `${note.body.replace(/\s+$/, '')}\n- [ ] ${text}` : `- [ ] ${text}`;
    setDraft('');
    void putBody(body);
  }

  return (
    <article className={className} style={style} onClick={openFromCard} data-note-id={note.id}>
      {/* The same corner pin as a note card: shown on hover, always when pinned. */}
      <button
        type="button"
        className={`note-card__pin${note.pinned ? ' note-card__pin--active' : ''}`}
        aria-pressed={note.pinned}
        aria-label={note.pinned ? 'Unpin list' : 'Pin list'}
        onClick={(e) => { stop(e); void togglePin(); }}
      >
        <Pin size={15} fill={note.pinned ? 'currentColor' : 'none'} />
      </button>
      {/* No title: the items are the card (it opens on a click anywhere). */}
      {(note.title.trim() || items.length === 0) && (
        <Link to={`/note/${encodeURIComponent(note.id)}`} className="todo-card__title-link">
          <h3 className={`note-card__title${note.title.trim() ? '' : ' is-untitled'}`}>{title}</h3>
        </Link>
      )}

      {items.length > 0 && (
        <span className="todo-card__progress">{done}/{items.length} done</span>
      )}

      <ul className="todo-card__list">
        {items.map(item => (
          <li
            key={item.line}
            className={`todo-card__item${item.checked ? ' is-done' : ''}`}
            style={item.depth ? { paddingLeft: `${Math.min(item.depth, 3) * 1.4}em` } : undefined}
          >
            <button
              type="button"
              role="checkbox"
              aria-checked={item.checked}
              // Named by the item's own text, so a screen reader says what is
              // being ticked rather than an unlabelled "checkbox".
              aria-labelledby={`${idBase}-item-${item.line}`}
              className="todo-card__check"
              onClick={(e) => { stop(e); toggle(item.line); }}
            >
              <span aria-hidden="true">{item.checked ? '✓' : ''}</span>
            </button>
            <span className="todo-card__main">
              <span className="todo-card__text" id={`${idBase}-item-${item.line}`}>{item.text ? <InlineMarkdown text={item.text} /> : '—'}</span>
              {item.due && (
                <DueChip
                  due={item.due}
                  dueTime={item.dueTime ?? null}
                  today={today}
                  item={item.text || '—'}
                  onChange={(due, time) => setDue(item.line, due, time)}
                />
              )}
            </span>
            {!item.due && (
              <DueChip
                due={null}
                dueTime={null}
                today={today}
                item={item.text || '—'}
                onChange={(due, time) => setDue(item.line, due, time)}
              />
            )}
            <button
              type="button"
              className="todo-card__remove"
              aria-label={`Remove “${item.text || 'empty item'}”`}
              data-tooltip="Remove item"
              onClick={(e) => { stop(e); void removeItem(item.line, item.text); }}
            >
              <X size={13} aria-hidden="true" />
            </button>
          </li>
        ))}
      </ul>

      {/* One quiet "…" at the end of the add row holds every list action. A
          floating hover rail here sat over the field and competed with the
          checklist's own controls; a single menu reads as part of the card. */}
      <div className="todo-card__add">
        <button type="button" className="todo-card__add-btn" aria-label="Add item" onClick={addItem}>
          <Plus size={16} />
        </button>
        <input
          className="todo-card__add-input"
          placeholder="Add item…"
          value={draft}
          onChange={(e) => setDraft(e.target.value)}
          onKeyDown={(e) => { if (e.key === 'Enter') { e.preventDefault(); addItem(); } }}
        />
        <CardMenu
          note={note}
          triggerClassName="todo-card__menu"
          onShare={() => setShareOpen(true)}
          onArchive={archive}
          onDelete={() => trashNote(note)}
        />
      </div>

      {shareOpen && <ShareDialog note={note} onClose={() => setShareOpen(false)} />}
    </article>
  );
}

// Memoised: the desk renders hundreds of these, and a card only needs to redraw
// when its own note changes — not when a sibling is recoloured or pinned.
export default memo(TodoCard);
