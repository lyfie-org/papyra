import { useEffect, useState, type FormEvent } from 'react';
import { Link, useSearchParams } from 'react-router-dom';
import { useQueryClient } from '@tanstack/react-query';
import BusyButton from '../components/BusyButton';
import CodeField from '../components/CodeField';
import { clearResume } from '../lib/resumeAfterSignIn';
import { useT } from '../i18n/store';
import './ConnectClipperPage.css';

const CHALLENGE = /^[0-9a-f]{64}$/;

export default function ConnectClipperPage() {
  const t = useT();
  const queryClient = useQueryClient();
  const [params] = useSearchParams();
  const challenge = params.get('challenge') ?? '';
  const name = (params.get('name') ?? '').trim().slice(0, 60) || t('clipper.connect.unnamed');
  const [code, setCode] = useState('');
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [done, setDone] = useState(false);

  useEffect(() => { clearResume(); }, []);

  async function allow(event: FormEvent) {
    event.preventDefault();
    if (code.length !== 6 || busy) return;
    setBusy(true);
    setError(null);
    try {
      const res = await fetch('/api/keys/pair', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ challenge, name, code }),
      });
      const data = (await res.json().catch(() => null)) as { error?: string } | null;
      setCode('');
      if (!res.ok) { setError(data?.error ?? t('clipper.connect.failed')); return; }
      setDone(true);
      void queryClient.invalidateQueries({ queryKey: ['apiKeys'] });
    } catch {
      setError(t('common.serverUnreachable'));
    } finally {
      setBusy(false);
    }
  }

  const shown = `${challenge.slice(0, 3)}-${challenge.slice(3, 6)}`.toUpperCase();

  return (
    <section className="connect-clipper">
      <h1 className="page-title">{t('clipper.connect.title')}</h1>
      {!CHALLENGE.test(challenge) ? (
        <p className="connect-clipper__text">{t('clipper.connect.invalid')}</p>
      ) : done ? (
        <>
          <p className="connect-clipper__text" role="status">{t('clipper.connect.done')}</p>
          <Link to="/" className="connect-clipper__quiet">{t('clipper.connect.back')}</Link>
        </>
      ) : (
        <form className="connect-clipper__form" onSubmit={(e) => void allow(e)}>
          <p className="connect-clipper__text">{t('clipper.connect.what', { name })}</p>
          <p className="connect-clipper__text">{t('clipper.connect.check')}</p>
          <p className="connect-clipper__code">{shown}</p>
          <CodeField value={code} onChange={setCode} invalid={error !== null} />
          {error && <p className="connect-clipper__error" role="alert">{error}</p>}
          <div className="connect-clipper__actions">
            <BusyButton type="submit" className="connect-clipper__allow" disabled={code.length !== 6} busy={busy} busyLabel={t('clipper.connect.allowing')}>
              {t('clipper.connect.allow')}
            </BusyButton>
            <Link to="/" className="connect-clipper__quiet">{t('clipper.connect.cancel')}</Link>
          </div>
        </form>
      )}
    </section>
  );
}
