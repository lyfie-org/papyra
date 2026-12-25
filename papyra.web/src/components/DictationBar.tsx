import { useEffect, useRef, useState } from 'react';
import { Link } from 'react-router-dom';
import { Check, Mic } from 'lucide-react';
import type { LexicalEditor } from 'lexical';
import { useT, type MessageKey } from '../i18n/store';
import { startDictation, type Dictation } from '../lib/dictation';
import { insertSpoken } from '../lib/editorVoice';
import { refreshMediaLimits } from '../lib/mediaLimits';
import './journal/VoiceRecorder.css';
import './VoiceTools.css';

type Phase = 'asking' | 'listening' | 'finishing' | 'unavailable' | 'error';

function whyNot(error: unknown): MessageKey {
  const name = error instanceof DOMException ? error.name : '';
  if (name === 'NotAllowedError' || name === 'SecurityError') return 'voice.error.blocked';
  if (name === 'NotFoundError' || name === 'OverconstrainedError') return 'voice.error.noMic';
  if (name === 'NotReadableError') return 'voice.error.busy';
  return 'voice.error.start';
}

export default function DictationBar({ editor, canSetUp, onClose }: {
  editor: LexicalEditor | null;
  canSetUp?: boolean;
  onClose: () => void;
}) {
  const t = useT();
  const [phase, setPhase] = useState<Phase>('asking');
  const [problem, setProblem] = useState<MessageKey>('voice.error.start');
  const [level, setLevel] = useState(0);
  const [pending, setPending] = useState(0);
  const [failed, setFailed] = useState(false);
  const session = useRef<Dictation | null>(null);
  const done = useRef<HTMLButtonElement>(null);
  const target = useRef(editor);
  useEffect(() => { target.current = editor; }, [editor]);

  useEffect(() => {
    let alive = true;
    void (async () => {
      const limits = await refreshMediaLimits();
      if (!alive) return;
      if (!limits?.dictation) { setPhase('unavailable'); return; }
      try {
        const started = await startDictation({
          onText: (text) => { setFailed(false); if (target.current) insertSpoken(target.current, text); },
          onLevel: setLevel,
          onPending: setPending,
          onFailed: () => setFailed(true),
        });
        if (!alive) { started.cancel(); return; }
        session.current = started;
        setPhase('listening');
      } catch (error) {
        if (alive) { setProblem(whyNot(error)); setPhase('error'); }
      }
    })();
    return () => {
      alive = false;
      session.current?.cancel();
      session.current = null;
    };
  }, []);

  useEffect(() => { if (phase === 'listening') done.current?.focus(); }, [phase]);

  const finish = async () => {
    setPhase('finishing');
    await session.current?.stop();
    session.current = null;
    onClose();
  };

  const state: MessageKey = phase === 'asking' ? 'voice.asking'
    : phase === 'finishing' ? 'voice.finishing'
    : phase === 'unavailable' ? 'voice.unavailable'
    : phase === 'error' ? problem
    : failed ? 'voice.error.write'
    : pending > 0 ? 'voice.writing'
    : 'voice.listening';

  return (
    <div
      className={`voice-recorder${phase === 'listening' ? ' is-recording' : ''}`}
      role="group"
      aria-label={t('voice.dictate')}
      onKeyDown={(e) => {
        if (e.key !== 'Escape' || phase === 'finishing') return;
        e.stopPropagation();
        if (phase === 'listening') void finish(); else onClose();
      }}
    >
      <Mic size={16} aria-hidden="true" className="voice-recorder__icon" />
      <p className="voice-recorder__state" role="status">{t(state)}</p>
      {phase === 'listening' && (
        <meter className="voice-level" min={0} max={0.2} value={Math.min(level, 0.2)} aria-label={t('voice.level')} />
      )}
      <span className="voice-recorder__actions">
        {phase === 'listening' && (
          <button ref={done} type="button" className="voice-recorder__stop" onClick={() => void finish()}>
            <Check size={14} aria-hidden="true" /> {t('voice.done')}
          </button>
        )}
        {phase !== 'listening' && phase !== 'finishing' && (
          <button type="button" className="voice-recorder__cancel" onClick={onClose}>{t('speech.close')}</button>
        )}
      </span>
      {phase === 'unavailable' && (
        <p className="voice-recorder__note">
          {canSetUp
            ? <Link to="/settings?tab=voice">{t('speech.recorder.setUp')}</Link>
            : t('voice.askAdmin')}
        </p>
      )}
    </div>
  );
}
