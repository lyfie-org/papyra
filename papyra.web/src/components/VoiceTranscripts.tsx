import { useCallback, useEffect, useLayoutEffect, useRef, useState, type RefObject } from 'react';
import { createPortal } from 'react-dom';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import type { LexicalEditor } from 'lexical';
import { CheckCircle2, Copy, FileText } from 'lucide-react';
import { useT } from '../i18n/store';
import { send } from '../hooks/useChannels';
import { MEDIA_TEXT_KEY, ownRecording, textPolling } from '../lib/voiceText';
import BusyButton from './BusyButton';
import './VoiceTranscripts.css';

type Add = (name: string, text: string) => boolean;

interface Card { name: string; host: HTMLElement }

const KEPT_FROM_EDITOR = ['keydown', 'keyup', 'keypress', 'beforeinput', 'click', 'dblclick', 'paste'] as const;
const keep = (event: Event) => event.stopPropagation();

export default function VoiceTranscripts({ editor, onAdd }: { editor: LexicalEditor | null; onAdd?: Add }) {
  const [cards, setCards] = useState<Card[]>([]);

  useEffect(() => {
    if (!editor) return;
    let observer: MutationObserver | undefined;
    const hosts = new Set<HTMLElement>();

    const scan = (root: HTMLElement) => {
      const found: Card[] = [];
      root.querySelectorAll<HTMLElement>('.luthor-media[data-luthor-media-kind="audio"]').forEach((figure) => {
        const name = ownRecording(figure.querySelector('audio')?.getAttribute('src'));
        if (!name) return;
        let host = figure.querySelector<HTMLElement>(':scope > .voice-chip-host');
        if (!host) {
          host = document.createElement('div');
          host.className = 'voice-chip-host';
          host.setAttribute('contenteditable', 'false');
          KEPT_FROM_EDITOR.forEach((type) => host!.addEventListener(type, keep));
          figure.appendChild(host);
          hosts.add(host);
        }
        host.dataset.recording = name;
        found.push({ name, host });
      });
      setCards((before) => (before.length === found.length && before.every((c, i) => c.host === found[i].host && c.name === found[i].name)
        ? before : found));
    };

    const stop = editor.registerRootListener((root) => {
      observer?.disconnect();
      if (!root) return;
      scan(root);
      observer = new MutationObserver(() => scan(root));
      observer.observe(root, { childList: true, subtree: true, attributes: true, attributeFilter: ['src'] });
    });

    return () => {
      stop();
      observer?.disconnect();
      hosts.forEach((h) => h.remove());
      setCards([]);
    };
  }, [editor]);

  return <>{cards.map((card, i) => createPortal(<Chip name={card.name} onAdd={onAdd} />, card.host, `${card.name}-${i}`))}</>;
}

function Chip({ name, onAdd }: { name: string; onAdd?: Add }) {
  const t = useT();
  const qc = useQueryClient();
  const [open, setOpen] = useState(false);
  const button = useRef<HTMLButtonElement>(null);
  const { data: state } = useQuery({
    queryKey: [...MEDIA_TEXT_KEY, name],
    queryFn: async () => (await send<{ text?: string | null }>('GET', `/api/media/${encodeURIComponent(name)}/meta`)).text ?? null,
    retry: false,
    refetchInterval: (query) => {
      if (query.state.data === 'pending') return textPolling.pendingMs;
      const waiting = query.state.data === null || query.state.data === 'available';
      return waiting && query.state.dataUpdateCount < 6 ? textPolling.newMs : false;
    },
  });
  const close = useCallback(() => {
    setOpen(false);
    button.current?.focus();
  }, []);

  if (state === 'pending') {
    return (
      <span className="voice-chip voice-chip--busy" role="status">
        <span className="voice-chip__spinner" aria-hidden="true" /> {t('speech.chip.pending')}
      </span>
    );
  }
  const ask = async () => {
    await send('POST', `/api/media/${encodeURIComponent(name)}/text/transcribe`).catch(() => undefined);
    await qc.invalidateQueries({ queryKey: [...MEDIA_TEXT_KEY, name] });
  };
  if (state === 'failed') {
    return (
      <span className="voice-chip voice-chip--failed">
        {t('speech.chip.failed')}
        <BusyButton type="button" className="voice-chip__button" busyLabel={t('speech.starting')} onClick={ask}>
          {t('speech.chip.retry')}
        </BusyButton>
      </span>
    );
  }
  if (state === 'limit') {
    return <span className="voice-chip voice-chip--failed">{t('speech.chip.limit')}</span>;
  }
  if (state === 'available') {
    return (
      <BusyButton type="button" className="voice-chip__button" busyLabel={t('speech.starting')} onClick={ask}>
        <FileText size={14} aria-hidden="true" /> {t('speech.chip.writeOut')}
      </BusyButton>
    );
  }
  if (state !== 'transcript') return null;

  return (
    <>
      <button ref={button} type="button" className="voice-chip__button" aria-haspopup="dialog" aria-expanded={open}
        onClick={() => setOpen((o) => !o)}>
        <FileText size={14} aria-hidden="true" /> {t('speech.chip.open')}
      </button>
      {open && createPortal(<Panel name={name} anchor={button} onAdd={onAdd} onClose={close} />, document.body)}
    </>
  );
}

function Panel({ name, anchor, onAdd, onClose }: {
  name: string; anchor: RefObject<HTMLButtonElement | null>; onAdd?: Add; onClose: () => void;
}) {
  const t = useT();
  const panel = useRef<HTMLDivElement>(null);
  const [copied, setCopied] = useState(false);
  const [at, setAt] = useState({ top: 0, left: 0 });
  const words = useQuery({
    queryKey: ['media-words', name],
    queryFn: async () => (await send<{ text: string }>('GET', `/api/media/${encodeURIComponent(name)}/text`)).text,
  });

  useLayoutEffect(() => {
    const rect = anchor.current?.getBoundingClientRect();
    if (!rect) return;
    const width = Math.min(360, window.innerWidth - 16);
    const height = panel.current?.offsetHeight ?? 0;
    const below = rect.bottom + 6;
    setAt({
      top: Math.max(8, below + height > window.innerHeight - 8 ? rect.top - height - 6 : below),
      left: Math.max(8, Math.min(rect.left, window.innerWidth - width - 8)),
    });
  }, [anchor, words.data]);

  useEffect(() => {
    panel.current?.focus();
    const outside = (e: PointerEvent) => {
      const target = e.target as Node;
      if (!panel.current?.contains(target) && !anchor.current?.contains(target)) onClose();
    };
    document.addEventListener('pointerdown', outside, true);
    return () => document.removeEventListener('pointerdown', outside, true);
  }, [anchor, onClose]);

  const keys = (e: React.KeyboardEvent) => {
    if (e.key === 'Escape') {
      e.preventDefault();
      e.stopPropagation();
      onClose();
      return;
    }
    if (e.key !== 'Tab' || !panel.current) return;
    const stops = Array.from(panel.current.querySelectorAll<HTMLElement>('button:not(:disabled)'));
    if (stops.length === 0) return;
    const edge = e.shiftKey ? stops[0] : stops[stops.length - 1];
    if (document.activeElement === edge || document.activeElement === panel.current) {
      e.preventDefault();
      (e.shiftKey ? stops[stops.length - 1] : stops[0]).focus();
    }
  };

  return (
    <div ref={panel} className="voice-panel" role="dialog" aria-label={t('speech.chip.open')} tabIndex={-1} style={at} onKeyDown={keys}>
      <p className="voice-panel__words">
        {words.data ?? (words.isError ? t('speech.panel.error') : t('speech.panel.loading'))}
      </p>
      <div className="voice-panel__actions">
        <button type="button" className="voice-chip__button" disabled={!words.data}
          onClick={() => { void navigator.clipboard?.writeText(words.data ?? '').then(() => setCopied(true)); }}>
          {copied ? <CheckCircle2 size={14} aria-hidden="true" /> : <Copy size={14} aria-hidden="true" />}
          {t(copied ? 'speech.panel.copied' : 'speech.panel.copy')}
        </button>
        {onAdd && (
          <button type="button" className="voice-chip__button" disabled={!words.data}
            onClick={() => { if (words.data && onAdd(name, words.data)) onClose(); }}>
            {t('speech.panel.add')}
          </button>
        )}
        <button type="button" className="voice-chip__button" onClick={onClose}>{t('speech.close')}</button>
      </div>
    </div>
  );
}
