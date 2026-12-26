import { useCallback, useEffect, useLayoutEffect, useRef, useState } from 'react';
import { AudioLines, Mic } from 'lucide-react';
import { useT } from '../i18n/store';
import { useDismiss } from '../hooks/useDismiss';
import { canRecordVoice } from '../lib/journalVoice';
import './NoteToolbar.css';
import './VoiceTools.css';

export default function VoiceMenu({ onDictate, onRecord, disabled, active, labelled, className = 'note-toolbar__btn' }: {
  onDictate: () => void;
  onRecord: () => void;
  disabled?: boolean;
  active?: boolean;
  labelled?: boolean;
  className?: string;
}) {
  const t = useT();
  const [able] = useState(canRecordVoice);
  const [open, setOpen] = useState(false);
  const wrap = useRef<HTMLSpanElement>(null);
  const trigger = useRef<HTMLButtonElement>(null);
  const first = useRef<HTMLButtonElement>(null);

  const close = useCallback(() => {
    if (wrap.current?.contains(document.activeElement)) trigger.current?.focus();
    setOpen(false);
  }, []);
  useDismiss(wrap, open, close);
  useEffect(() => { if (open) first.current?.focus(); }, [open]);
  const list = useRef<HTMLSpanElement>(null);
  useLayoutEffect(() => {
    const el = list.current;
    if (!open || !el) return;
    const box = el.getBoundingClientRect();
    const bounds = wrap.current?.closest('footer')?.getBoundingClientRect();
    if (!bounds) return;
    const spill = box.right - (bounds.right - 8);
    if (spill > 0) el.style.left = `${-Math.min(spill, box.left - bounds.left - 8)}px`;
  }, [open]);

  if (!able) return null;

  const pick = (run: () => void) => { setOpen(false); run(); };

  return (
    <span className="voice-menu" ref={wrap}>
      <button ref={trigger} type="button" className={`${className}${active ? ' is-active' : ''}`} disabled={disabled}
        aria-label={t('voice.menu')} aria-expanded={open} data-tooltip={open ? undefined : t('voice.menu.tip')}
        onClick={() => setOpen((o) => !o)}>
        <Mic size={labelled ? 14 : 18} aria-hidden="true" />{labelled && ` ${t('voice.menu')}`}
      </button>
      {open && (
        <span ref={list} className="voice-menu__list" role="group" aria-label={t('voice.menu')}>
          <button ref={first} type="button" className="voice-menu__item" onClick={() => pick(onDictate)}>
            <Mic size={16} aria-hidden="true" />
            <span className="voice-menu__name">{t('voice.dictate')}</span>
            <span className="voice-menu__hint">{t('voice.dictate.tip')}</span>
          </button>
          <button type="button" className="voice-menu__item" onClick={() => pick(onRecord)}>
            <AudioLines size={16} aria-hidden="true" />
            <span className="voice-menu__name">{t('voice.record')}</span>
            <span className="voice-menu__hint">{t('voice.record.tip')}</span>
          </button>
        </span>
      )}
    </span>
  );
}
