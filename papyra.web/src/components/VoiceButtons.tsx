import { useState } from 'react';
import { AudioLines, Mic } from 'lucide-react';
import { useT } from '../i18n/store';
import { canRecordVoice } from '../lib/journalVoice';
import './VoiceTools.css';

export default function VoiceButtons({ onDictate, onRecord, disabled }: {
  onDictate: () => void;
  onRecord: () => void;
  disabled?: boolean;
}) {
  const t = useT();
  const [able] = useState(canRecordVoice);
  if (!able) return null;
  return (
    <span className="voice-buttons">
      <button type="button" className="voice-button" disabled={disabled} onClick={onDictate} data-tooltip={t('voice.dictate.tip')}>
        <Mic size={14} aria-hidden="true" /> {t('voice.dictate')}
      </button>
      <button type="button" className="voice-button" disabled={disabled} onClick={() => onRecord()} data-tooltip={t('voice.record.tip')}>
        <AudioLines size={14} aria-hidden="true" /> {t('voice.record')}
      </button>
    </span>
  );
}
