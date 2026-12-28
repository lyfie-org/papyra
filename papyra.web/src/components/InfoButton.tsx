import { useCallback, useEffect, useId, useRef, useState } from 'react';
import { createPortal } from 'react-dom';
import { Info, X } from 'lucide-react';
import { useT } from '../i18n/store';
import type { HelpTopic } from '../lib/helpTopics';
import './InfoButton.css';

export default function InfoButton({ topic }: { topic: HelpTopic }) {
  const t = useT();
  const [open, setOpen] = useState(false);
  const button = useRef<HTMLButtonElement>(null);
  const close = useCallback(() => {
    setOpen(false);
    button.current?.focus();
  }, []);

  return (
    <>
      <button ref={button} type="button" className="info-button" aria-haspopup="dialog" aria-expanded={open}
        aria-label={t('help.open')} data-tooltip={t('help.open')} onClick={() => setOpen(true)}>
        <Info size={18} aria-hidden="true" />
      </button>
      {open && createPortal(<InfoDialog topic={topic} onClose={close} />, document.body)}
    </>
  );
}

function InfoDialog({ topic, onClose }: { topic: HelpTopic; onClose: () => void }) {
  const t = useT();
  const id = useId();
  const dialog = useRef<HTMLDivElement>(null);
  useEffect(() => { dialog.current?.focus(); }, []);

  const keys = (e: React.KeyboardEvent) => {
    if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); onClose(); return; }
    if (e.key !== 'Tab' || !dialog.current) return;
    const stops = Array.from(dialog.current.querySelectorAll<HTMLElement>('a[href], button'));
    const edge = e.shiftKey ? stops[0] : stops[stops.length - 1];
    if (document.activeElement === edge || document.activeElement === dialog.current) {
      e.preventDefault();
      (e.shiftKey ? stops[stops.length - 1] : stops[0])?.focus();
    }
  };

  return (
    <div className="info-scrim" onPointerDown={(e) => { if (e.target === e.currentTarget) onClose(); }}>
      <div ref={dialog} className="info-dialog" role="dialog" aria-modal="true" aria-labelledby={id} tabIndex={-1} onKeyDown={keys}>
        <header className="info-dialog__head">
          <h2 id={id} className="info-dialog__title">{t(topic.title)}</h2>
          <button type="button" className="info-dialog__close" aria-label={t('speech.close')} onClick={onClose}>
            <X size={18} aria-hidden="true" />
          </button>
        </header>
        <p className="info-dialog__what">{t(topic.what)}</p>
        <h3 className="info-dialog__how">{t('help.how')}</h3>
        <ol className="info-dialog__steps">
          {topic.steps.map((step) => <li key={step}>{t(step)}</li>)}
        </ol>
        <footer className="info-dialog__foot">
          {topic.docs && (
            <a href={`https://papyra.app/docs/${topic.docs}`} target="_blank" rel="noreferrer">{t('help.guide')}</a>
          )}
          <button type="button" className="info-dialog__ok" onClick={onClose}>{t('help.gotIt')}</button>
        </footer>
      </div>
    </div>
  );
}
