import { useEffect, useState, type FormEvent } from 'react';
import { Link, useNavigate, useSearchParams } from 'react-router-dom';
import { useQueryClient } from '@tanstack/react-query';
import BusyButton from '../components/BusyButton';
import { readShared } from '../lib/sharedContent';
import { clearResume } from '../lib/resumeAfterSignIn';
import { putNote } from '../lib/notesApi';
import { discardUnsent } from '../lib/unsent';
import { uuid } from '../lib/uuid';
import { useT } from '../i18n/store';
import './SharePage.css';

const INBOX = 'Inbox';

export default function SharePage() {
  const t = useT();
  const navigate = useNavigate();
  const queryClient = useQueryClient();
  const [params] = useSearchParams();
  const [shared] = useState(() => readShared(params));
  const [title, setTitle] = useState(shared.title);
  const [note, setNote] = useState('');
  const [tags, setTags] = useState('');
  const [collection, setCollection] = useState('');
  const [readIt, setReadIt] = useState(true);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [saved, setSaved] = useState<{ id: string; created: boolean } | null>(null);

  useEffect(() => { clearResume(); }, []);

  const tagList = tags.split(',').map((s) => s.trim().replace(/^#/, '')).filter(Boolean);

  async function saveClip(url: string) {
    const res = await fetch('/api/clip', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        url,
        title: title.trim() || undefined,
        selection: shared.text || undefined,
        note: note.trim() || undefined,
        tags: tagList,
        collection: collection.trim() || undefined,
        fetch: !shared.text && readIt,
      }),
    });
    const data = (await res.json().catch(() => null)) as { id?: string; created?: boolean; error?: string } | null;
    if (!res.ok || !data?.id) { setError(data?.error ?? t('share.failed')); return; }
    setSaved({ id: data.id, created: data.created !== false });
  }

  async function saveNote() {
    const id = uuid();
    const body = [note.trim(), shared.text].filter(Boolean).join('\n\n');
    const outcome = await putNote(id, {
      title: title.trim(), tags: [collection.trim() || INBOX, ...tagList], color: null,
      pinned: false, archived: false, kind: 'note', body,
    }, 'new');
    if (outcome === 'refused') {
      await discardUnsent('note', id);
      setError(t('share.failed'));
      return;
    }
    setSaved({ id, created: true });
  }

  async function save(event: FormEvent) {
    event.preventDefault();
    if (busy) return;
    setBusy(true);
    setError(null);
    try {
      if (shared.url) await saveClip(shared.url);
      else await saveNote();
      void queryClient.invalidateQueries({ queryKey: ['notes'] });
      navigate('/share', { replace: true });
    } catch {
      setError(t('common.serverUnreachable'));
    } finally {
      setBusy(false);
    }
  }

  if (!shared.url && !shared.text && !shared.title) {
    return (
      <section className="share-page">
        <h1 className="page-title">{t('share.title')}</h1>
        <p className="share-page__text">{t('share.nothing')}</p>
        <Link to="/" className="share-page__link">{t('share.back')}</Link>
      </section>
    );
  }

  return (
    <section className="share-page">
      <h1 className="page-title">{t('share.title')}</h1>
      {saved ? (
        <>
          <p className="share-page__text" role="status">{t(saved.created ? 'share.saved' : 'share.already')}</p>
          <Link to={`/note/${encodeURIComponent(saved.id)}`} className="share-page__link">{t('share.open')}</Link>
          <Link to="/" className="share-page__link">{t('share.back')}</Link>
        </>
      ) : (
        <form className="share-page__form" onSubmit={(e) => void save(e)}>
          {shared.url && <p className="share-page__url">{shared.url}</p>}
          {shared.text && <blockquote className="share-page__quote">{shared.text}</blockquote>}
          <label className="share-page__field">
            <span>{t('share.name')}</span>
            <input type="text" value={title} onChange={(e) => setTitle(e.target.value)} />
          </label>
          <label className="share-page__field">
            <span>{t('share.note')}</span>
            <textarea rows={3} value={note} onChange={(e) => setNote(e.target.value)} />
          </label>
          <label className="share-page__field">
            <span>{t('share.collection')}</span>
            <input type="text" value={collection} placeholder={INBOX} onChange={(e) => setCollection(e.target.value)} />
          </label>
          <label className="share-page__field">
            <span>{t('share.tags')}</span>
            <input type="text" value={tags} onChange={(e) => setTags(e.target.value)} />
          </label>
          {shared.url && !shared.text && (
            <label className="share-page__check">
              <input type="checkbox" checked={readIt} onChange={(e) => setReadIt(e.target.checked)} />
              <span>{t('share.readIt')}</span>
            </label>
          )}
          {error && <p className="share-page__error" role="alert">{error}</p>}
          <div className="share-page__actions">
            <BusyButton type="submit" className="share-page__save" busy={busy} busyLabel={t('share.saving')}>{t('share.save')}</BusyButton>
            <Link to="/" className="share-page__link">{t('share.cancel')}</Link>
          </div>
        </form>
      )}
    </section>
  );
}
