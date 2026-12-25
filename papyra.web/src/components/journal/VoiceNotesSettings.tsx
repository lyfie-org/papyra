import { Link } from 'react-router-dom';
import { useT } from '../../i18n/store';
import { useSaveMySpeech, useTranscription, type Transcription } from '../../hooks/useTranscription';
import { useJournalEnabled } from '../../hooks/useJournal';
import LoadingBar from '../LoadingBar';
import { SettingGroup } from '../SettingRow';

export default function VoiceNotesSettings() {
  const t = useT();
  const { data, isPending } = useTranscription();

  return (
    <SettingGroup title={t('speech.title')} id="voice-notes">
      {isPending && <LoadingBar label={t('speech.title')} />}
      {data && <Mine speech={data} />}
    </SettingGroup>
  );
}

function Mine({ speech }: { speech: Transcription }) {
  const t = useT();
  const save = useSaveMySpeech();
  const journal = useJournalEnabled();
  const external = speech.engine === 'external' && !!speech.host;
  const available = external || (speech.engine === 'local' && speech.state === 'ready');
  const writeOut = save.isPending && save.variables?.writeOut !== undefined ? save.variables.writeOut : speech.mine.writeOut;
  const add = save.isPending && save.variables?.addAutomatically !== undefined ? save.variables.addAutomatically : speech.mine.addAutomatically;

  return (
    <>
      {!available && (
        <div className="setting-row">
          <p className="setting-row__hint">
            {t(speech.engine === 'off' ? 'speech.mine.off' : 'speech.mine.notReady')}
          </p>
        </div>
      )}
      {available && (
        <div className="setting-row">
          <div className="setting-row__line">
            <label className="settings__field settings__field--inline">
              <input type="checkbox" role="switch" className="switch" checked={writeOut}
                onChange={e => save.mutate({ writeOut: e.target.checked, host: speech.host ?? undefined })} />
              <span className="setting-row__text">
                <span className="setting-row__label">{t('speech.mine.writeOut')}</span>
                <span className="setting-row__hint">
                  {external ? t('speech.mine.sentTo', { host: speech.host! }) : t('speech.hint')}
                </span>
              </span>
            </label>
          </div>
        </div>
      )}
      {available && journal && writeOut && (
        <div className="setting-row">
          <div className="setting-row__line">
            <label className="settings__field settings__field--inline">
              <input type="checkbox" role="switch" className="switch" checked={add}
                onChange={e => save.mutate({ addAutomatically: e.target.checked })} />
              <span className="setting-row__text">
                <span className="setting-row__label">{t('speech.mine.add')}</span>
              </span>
            </label>
          </div>
        </div>
      )}
      {speech.usage && (
        <div className="setting-row">
          <p className="setting-row__hint">
            {t('speech.mine.usage', { used: speech.usage.usedMinutes, cap: speech.usage.capMinutes })}
          </p>
        </div>
      )}
      {speech.canManage && (
        <div className="setting-row">
          <div className="setting-row__line">
            <div className="setting-row__text">
              <span className="setting-row__label">{t('speech.mine.server')}</span>
              <span className="setting-row__hint">{t('speech.mine.serverHint')}</span>
            </div>
            <Link className="setting-row__action" to="/settings?tab=voice">{t('speech.mine.admin')}</Link>
          </div>
        </div>
      )}
      {save.error && <p className="settings__error" role="alert">{save.error.message}</p>}
    </>
  );
}
