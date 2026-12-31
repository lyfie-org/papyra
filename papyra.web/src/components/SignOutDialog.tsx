import { useEffect, useRef, useState } from 'react';
import { createPortal } from 'react-dom';
import BusyButton from './BusyButton';
import { useDialogFocus } from '../hooks/useDialogFocus';
import { useT } from '../i18n/store';
import { downloadUnsent, type UnsentItem } from '../lib/unsent';
import './UnsentEdits.css';

export default function SignOutDialog({ items, onStay, onLeave }: {
  items: UnsentItem[];
  onStay: () => void;
  onLeave: () => Promise<void>;
}) {
  const t = useT();
  const ref = useRef<HTMLDivElement | null>(null);
  const stay = useRef<HTMLButtonElement | null>(null);
  useDialogFocus(ref);
  useEffect(() => { stay.current?.focus(); }, []);
  const [saved, setSaved] = useState(false);
  const readable = items.filter((i) => i.text !== null);
  const hidden = items.filter((i) => i.hidden).length;

  return createPortal(
    <div className="unsent" onKeyDown={(e) => { if (e.key === 'Escape') { e.stopPropagation(); onStay(); } }}>
      <div ref={ref} className="unsent__card" role="alertdialog" aria-modal="true"
        aria-labelledby="signout-title" aria-describedby="signout-body">
        <h2 id="signout-title" className="unsent__title">{t('signOut.title')}</h2>
        <p id="signout-body" className="unsent__lede">{t('signOut.body', { count: items.length })}</p>
        {hidden > 0 && <p className="unsent__lede">{t('signOut.locked', { count: hidden })}</p>}
        <p className="unsent__why" role="status">{saved ? t('signOut.downloaded') : ''}</p>
        <div className="unsent__foot">
          <button ref={stay} type="button" className="unsent__btn" onClick={onStay}>{t('signOut.stay')}</button>
          {readable.length > 0 && (
            <button type="button" className="unsent__btn"
              onClick={() => { downloadUnsent(readable, t('unsent.untitled')); setSaved(true); }}>
              {t('signOut.download')}
            </button>
          )}
          <BusyButton type="button" className="unsent__btn unsent__btn--danger" busyLabel={t('signOut.leaving')} onClick={onLeave}>
            {t('signOut.leave')}
          </BusyButton>
        </div>
      </div>
    </div>,
    document.body,
  );
}
