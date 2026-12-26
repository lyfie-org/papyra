import { useEffect, useState, type FormEvent } from 'react';
import { Link, useSearchParams } from 'react-router-dom';
import { useQueryClient } from '@tanstack/react-query';
import { Check, Scissors, ShieldCheck, X } from 'lucide-react';
import logo from '../assets/papyra_logo.png';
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

  const valid = CHALLENGE.test(challenge);

  return (
    <section className="connect-clipper">
      <div className={`connect-clipper__pair${done ? ' is-joined' : ''}`} aria-hidden="true">
        <span className="connect-clipper__mark"><img src={logo} alt="" width={36} height={36} /></span>
        <span className="connect-clipper__link">{done && <Check size={14} strokeWidth={3} />}</span>
        <span className="connect-clipper__mark"><Scissors size={26} /></span>
      </div>
      <h1 className="page-title">{t('clipper.connect.title')}</h1>
      {!valid ? (
        <p className="connect-clipper__text">{t('clipper.connect.invalid')}</p>
      ) : done ? (
        <>
          <ShieldCheck className="connect-clipper__success" size={56} strokeWidth={1.5} aria-hidden="true" />
          <p className="connect-clipper__text" role="status">{t('clipper.connect.done')}</p>
          <Link to="/" className="connect-clipper__quiet">{t('clipper.connect.back')}</Link>
        </>
      ) : (
        <form className="connect-clipper__form" onSubmit={(e) => void allow(e)}>
          <p className="connect-clipper__text">{t('clipper.connect.what', { name })}</p>
          <ul className="connect-clipper__rights">
            <li><Check size={16} strokeWidth={3} aria-hidden="true" />{t('clipper.connect.can')}</li>
            <li className="is-refused"><X size={16} strokeWidth={3} aria-hidden="true" />{t('clipper.connect.cannot')}</li>
          </ul>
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
