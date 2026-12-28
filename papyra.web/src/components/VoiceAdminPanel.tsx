import { useState, type FormEvent } from 'react';
import { CheckCircle2, Send } from 'lucide-react';
import { useT, type MessageKey } from '../i18n/store';
import {
  useSaveSpeechAdmin, useSpeechAdmin, useTestSpeechAdmin, useTranscription,
  type SpeechAdmin, type SpeechAdminWrite, type SpeechEngine,
} from '../hooks/useTranscription';
import type { ApiError } from '../hooks/useChannels';
import { MASKED_SECRET } from '../lib/autofill';
import BusyButton from './BusyButton';
import LoadingBar from './LoadingBar';
import SettingRow, { SettingGroup } from './SettingRow';
import SpeechModelRow from './SpeechModelRow';
import './ChannelCards.css';

const ENGINES: Record<SpeechEngine, MessageKey> = {
  off: 'speech.engine.off', local: 'speech.engine.local', external: 'speech.engine.external',
};

const TESTS: Record<string, MessageKey> = {
  key: 'speech.test.key', too_large: 'speech.test.refused', refused: 'speech.test.refused',
  blocked: 'speech.test.blocked', unreachable: 'speech.test.unreachable',
};

export default function VoiceAdminPanel() {
  const t = useT();
  const admin = useSpeechAdmin();
  const speech = useTranscription();
  const save = useSaveSpeechAdmin();
  const [chosen, setChosen] = useState<SpeechEngine | null>(null);

  if (admin.isPending || speech.isPending) return <div className="settings__panel"><LoadingBar label={t('speech.title')} /></div>;
  if (!admin.data || !speech.data) return <div className="settings__panel"><p className="settings__error" role="alert">{t('speech.loadFailed')}</p></div>;

  const engine = chosen ?? admin.data.engine;
  const choose = (next: SpeechEngine) => {
    save.reset();
    if (next === 'external' && !(admin.data.url && admin.data.model)) {
      setChosen(next);
      return;
    }
    setChosen(next);
    save.mutate({ engine: next }, { onSettled: () => setChosen(null) });
  };

  return (
    <div className="settings__panel">
      <SettingGroup title={t('speech.engine.title')} id="speech-engine">
        <div className="setting-row">
          <p className="setting-row__line setting-row__hint">{t('speech.intro')}</p>
        </div>
        {admin.data.externalAvailable && <div className="setting-row">
          <fieldset className="channel-tier speech-engines">
            <legend>{t('speech.engine.legend')}</legend>
            {(Object.keys(ENGINES) as SpeechEngine[]).map(option => (
              <label key={option}>
                <input type="radio" name="speech-engine" checked={engine === option} onChange={() => choose(option)} />
                {t(ENGINES[option])}
              </label>
            ))}
          </fieldset>
        </div>}
        {(engine === 'local' || !admin.data.externalAvailable) && (
          <SpeechModelRow speech={speech.data} engineOff={engine === 'off'} turnOn={() => save.mutateAsync({ engine: 'local' })} />
        )}
        {engine === 'external' && <External admin={admin.data} onSaved={() => setChosen(null)} />}
        {save.error && engine !== 'external' && <p className="settings__error" role="alert">{save.error.message}</p>}
      </SettingGroup>
    </div>
  );
}

function External({ admin, onSaved }: { admin: SpeechAdmin; onSaved: () => void }) {
  const t = useT();
  const saved = !!(admin.url && admin.model);

  return (
    <SettingRow
      label={t('speech.service.label')}
      value={saved ? t('speech.service.value', { model: admin.model, url: admin.url }) : null}
      empty={t('speech.off')}
      hint={t('speech.service.hint')}
      action={saved ? t('speech.change') : t('speech.setUp')}
      open={saved ? undefined : true}
    >
      {(close) => <ServiceForm admin={admin} close={() => { onSaved(); close(); }} />}
    </SettingRow>
  );
}

function ServiceForm({ admin, close }: { admin: SpeechAdmin; close: () => void }) {
  const t = useT();
  const save = useSaveSpeechAdmin();
  const test = useTestSpeechAdmin();
  const [url, setUrl] = useState(admin.url);
  const [key, setKey] = useState('');
  const [model, setModel] = useState(admin.model);
  const [metered, setMetered] = useState(admin.metered);
  const [cap, setCap] = useState(admin.capMinutes ? String(admin.capMinutes) : '');

  const error = (save.error ?? test.error) as ApiError | null;
  const needsAllow = error?.code === 'host_not_allowed' || error?.code === 'needs_https';
  const address = (): SpeechAdminWrite => ({ url: url.trim(), model: model.trim(), ...(key.trim() ? { key: key.trim() } : {}) });
  const write = (allowHost: boolean) => {
    test.reset();
    save.mutate(
      { engine: 'external', ...address(), metered, capMinutes: metered ? Number(cap) || 0 : 0, ...(allowHost ? { allowHost: true } : {}) },
      { onSuccess: close });
  };
  const ready = url.trim() !== '' && model.trim() !== '';

  return (
    <form className="settings__form" onSubmit={(e: FormEvent) => { e.preventDefault(); write(false); }}>
      <label className="settings__field">{t('speech.service.url')}
        <input type="url" value={url} placeholder="https://api.openai.com/v1" autoComplete="off" spellCheck={false}
          onChange={e => setUrl(e.target.value)} />
      </label>
      <label className="settings__field">{t('speech.service.key')}
        <input {...MASKED_SECRET} value={key} placeholder={admin.hasKey ? t('speech.service.keyKept') : ''} onChange={e => setKey(e.target.value)} />
      </label>
      <label className="settings__field">{t('speech.service.model')}
        <input type="text" value={model} placeholder="whisper-1" autoComplete="off" spellCheck={false} onChange={e => setModel(e.target.value)} />
      </label>
      <label className="settings__field settings__field--inline">
        <input type="checkbox" role="switch" className="switch" checked={metered} onChange={e => setMetered(e.target.checked)} />
        <span>{t('speech.service.metered')}</span>
      </label>
      {metered && (
        <label className="settings__field">{t('speech.service.cap')}
          <input type="number" min={0} value={cap} placeholder={t('speech.service.unlimited')} onChange={e => setCap(e.target.value)} />
        </label>
      )}
      {error && (
        <div className="settings__error" role="alert">
          {error.message}
          {needsAllow && (
            <button type="button" className="settings__btn settings__btn--quiet" onClick={() => write(true)}>
              {t('speech.service.allow', { host: error.host ?? url })}
            </button>
          )}
        </div>
      )}
      <div className="settings__form-actions">
        <BusyButton type="submit" className="settings__btn" disabled={!ready} busy={save.isPending} busyLabel={t('speech.saving')}>
          {t('speech.save')}
        </BusyButton>
        <BusyButton type="button" className="settings__btn settings__btn--quiet" disabled={!ready} busy={test.isPending}
          busyLabel={t('speech.testing')} onClick={() => { save.reset(); test.mutate(address()); }}>
          <Send size={15} aria-hidden="true" /> {t('speech.test.send')}
        </BusyButton>
        {admin.url && <button type="button" className="settings__btn settings__btn--quiet" onClick={close}>{t('speech.close')}</button>}
      </div>
      <div aria-live="polite">
        {test.data?.ok && <p className="settings__msg"><CheckCircle2 size={15} aria-hidden="true" /> {t('speech.test.ok')}</p>}
        {test.data && !test.data.ok && <p className="settings__error">{t(TESTS[test.data.code ?? ''] ?? 'speech.test.refused')}</p>}
      </div>
    </form>
  );
}
