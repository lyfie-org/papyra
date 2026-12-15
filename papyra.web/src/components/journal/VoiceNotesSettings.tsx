import { useState } from 'react';
import { useT, type MessageKey } from '../../i18n/store';
import {
  useCancelSpeechDownload, useRemoveSpeechModel, useStartSpeechDownload, useTranscription,
  type SpeechError, type Transcription,
} from '../../hooks/useTranscription';
import BusyButton from '../BusyButton';
import LoadingBar from '../LoadingBar';
import SettingRow, { SettingGroup } from '../SettingRow';
import './VoiceNotesSettings.css';

const MODELS: Record<string, MessageKey> = {
  'base.en': 'speech.model.baseEn', 'tiny.en': 'speech.model.tinyEn', tiny: 'speech.model.tiny', base: 'speech.model.base',
};

const ERRORS: Record<SpeechError, MessageKey> = {
  network: 'speech.error.network', refused: 'speech.error.refused', checksum: 'speech.error.checksum',
  disk_space: 'speech.error.diskSpace', load_failed: 'speech.error.loadFailed', missing_file: 'speech.error.missingFile',
};

export default function VoiceNotesSettings() {
  const t = useT();
  const { data, isPending } = useTranscription();

  return (
    <SettingGroup title={t('speech.title')} id="voice-notes">
      {isPending && <LoadingBar label={t('speech.title')} />}
      {data && <Row speech={data} />}
    </SettingGroup>
  );
}

function Row({ speech }: { speech: Transcription }) {
  const t = useT();
  const start = useStartSpeechDownload();
  const cancel = useCancelSpeechDownload();
  const remove = useRemoveSpeechModel();
  const [picked, setPicked] = useState<string | null>(null);

  const label = (id: string) => {
    const bytes = speech.models.find(m => m.id === id)?.bytes ?? 0;
    return MODELS[id] ? t(MODELS[id], { size: Math.round(bytes / 1_000_000) }) : id;
  };
  const percent = speech.total > 0 ? Math.min(100, Math.floor((speech.done / speech.total) * 100)) : 0;
  const value = speech.state === 'downloading' ? t('speech.downloading', { percent })
    : speech.state === 'checking' ? t('speech.checking')
    : speech.state === 'error' ? t(ERRORS[speech.error ?? 'load_failed'])
    : speech.state === 'ready' ? (speech.managedByConfig || !speech.active ? t('speech.readyManaged') : t('speech.ready', { model: label(speech.active) }))
    : t('speech.off');

  const editable = speech.canManage && !speech.managedByConfig && speech.state !== 'downloading' && speech.state !== 'checking';
  const model = picked ?? speech.active ?? speech.model ?? speech.models[0]?.id ?? '';
  const failure = start.error ?? cancel.error ?? remove.error;

  return (
    <>
      <SettingRow
        label={t('speech.row')}
        value={<span role="status">{value}</span>}
        hint={!speech.canManage && speech.state !== 'ready' ? t('speech.askAdmin') : t('speech.hint')}
        action={speech.state === 'ready' ? t('speech.change') : t('speech.setUp')}
      >
        {editable ? (close) => (
          <div className="settings__form">
            <label className="settings__field">{t('speech.model.label')}
              <select className="settings__select" value={model} onChange={e => setPicked(e.target.value)}>
                {speech.models.map(m => <option key={m.id} value={m.id}>{label(m.id)}</option>)}
              </select>
            </label>
            <p className="setting-row__hint">{t('speech.source')}</p>
            <div className="settings__form-actions">
              <BusyButton type="button" className="settings__btn" busy={start.isPending} busyLabel={t('speech.starting')}
                disabled={speech.state === 'ready' && model === speech.active}
                onClick={() => start.mutate(model, { onSuccess: close })}>
                {t('speech.download')}
              </BusyButton>
              {speech.active && (
                <BusyButton type="button" className="settings__btn settings__btn--quiet" busy={remove.isPending} busyLabel={t('speech.removing')}
                  onClick={() => remove.mutate(undefined, { onSuccess: close })}>
                  {t('speech.remove')}
                </BusyButton>
              )}
              <button type="button" className="settings__btn settings__btn--quiet" onClick={() => { setPicked(null); close(); }}>
                {t('speech.close')}
              </button>
            </div>
          </div>
        ) : undefined}
      </SettingRow>
      {speech.state === 'downloading' && (
        <div className="setting-row">
          <div className="setting-row__line">
            <progress className="speech-progress" max={100} value={percent} aria-label={t('speech.dock')} />
            {speech.canManage && (
              <BusyButton type="button" className="setting-row__action" busy={cancel.isPending} busyLabel={t('speech.stopping')}
                onClick={() => cancel.mutate(undefined)}>
                {t('speech.cancel')}
              </BusyButton>
            )}
          </div>
        </div>
      )}
      {failure && <p className="settings__error" role="alert">{failure.message}</p>}
    </>
  );
}
