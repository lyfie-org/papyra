import { useState } from 'react';
import { Link } from 'react-router-dom';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import BusyButton from './BusyButton';
import { SettingGroup } from './SettingRow';
import { useToast } from '../lib/toastContext';
import { publicOrigin } from '../lib/basePath';
import { useT } from '../i18n/store';
import './ClipperSettings.css';

const DOWNLOAD = 'https://github.com/lyfie-org/papyra/releases/latest';
const TEST_URL = 'https://papyra.app/docs/clipper';

interface KeyRow { id: number; name: string; scope?: string }

function Row({ label, value, hint, children }: { label: string; value: React.ReactNode; hint?: string; children?: React.ReactNode }) {
  return (
    <div className="setting-row">
      <div className="setting-row__line">
        <div className="setting-row__text">
          <span className="setting-row__label">{label}</span>
          <span className="setting-row__value">{value}</span>
          {hint && <span className="setting-row__hint">{hint}</span>}
        </div>
        {children}
      </div>
    </div>
  );
}

export default function ClipperSettings() {
  const t = useT();
  const queryClient = useQueryClient();
  const { toast } = useToast();
  const address = publicOrigin();
  const [tested, setTested] = useState<{ id: string; created: boolean } | null>(null);
  const [error, setError] = useState<string | null>(null);
  const { data: keys } = useQuery<KeyRow[]>({
    queryKey: ['apiKeys'],
    queryFn: async () => {
      const res = await fetch('/api/keys');
      if (!res.ok) throw new Error(String(res.status));
      return (await res.json()) as KeyRow[];
    },
  });
  const connected = (keys ?? []).filter((k) => k.scope === 'capture');

  async function copy() {
    try {
      await navigator.clipboard.writeText(address);
      toast(t('clipper.settings.copied'));
    } catch {
      toast(t('clipper.settings.copyFailed'));
    }
  }

  async function test() {
    setError(null);
    setTested(null);
    try {
      const res = await fetch('/api/clip', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ url: TEST_URL, title: t('clipper.settings.testTitle'), note: t('clipper.settings.testNote') }),
      });
      const data = (await res.json().catch(() => null)) as { id?: string; created?: boolean; error?: string } | null;
      if (!res.ok || !data?.id) { setError(data?.error ?? t('clipper.settings.testFailed')); return; }
      setTested({ id: data.id, created: data.created !== false });
      void queryClient.invalidateQueries({ queryKey: ['notes'] });
    } catch {
      setError(t('common.serverUnreachable'));
    }
  }

  return (
    <div className="settings__panel clipper-settings">
      <SettingGroup title={t('clipper.settings.extension')} id="clipper-extension" footer={t('clipper.settings.connectHow')}>
        <Row label={t('clipper.settings.get')} value={t('clipper.settings.browsers')}>
          <a className="setting-row__action" href={DOWNLOAD} target="_blank" rel="noreferrer">{t('clipper.settings.download')}</a>
        </Row>
        <Row label={t('clipper.settings.address')} value={<code>{address}</code>}>
          <button type="button" className="setting-row__action" onClick={() => void copy()}>{t('clipper.settings.copy')}</button>
        </Row>
        <Row
          label={t('clipper.settings.connected')}
          value={connected.length === 0 ? t('clipper.settings.none') : connected.map((k) => k.name).join(', ')}
        >
          <Link className="setting-row__action" to="/settings?tab=keys">{t('clipper.settings.manage')}</Link>
        </Row>
      </SettingGroup>

      <SettingGroup title={t('clipper.settings.try')} id="clipper-test">
        <Row label={t('clipper.settings.testClip')} value={t('clipper.settings.testSample')} hint={t('clipper.settings.testWhat')}>
          <BusyButton type="button" className="setting-row__action" busyLabel={t('clipper.settings.testing')} onClick={test}>
            {t('clipper.settings.testSave')}
          </BusyButton>
        </Row>
        {tested && (
          <div className="setting-row"><div className="setting-row__line">
            <p className="clipper-settings__result" role="status">
              {t(tested.created ? 'clipper.settings.testSaved' : 'clipper.settings.testExisting')}{' '}
              <Link to={`/note/${encodeURIComponent(tested.id)}`}>{t('share.open')}</Link>
            </p>
          </div></div>
        )}
        {error && (
          <div className="setting-row"><div className="setting-row__line">
            <p className="clipper-settings__result is-error" role="alert">{error}</p>
          </div></div>
        )}
      </SettingGroup>

      <SettingGroup title={t('clipper.settings.android')} id="clipper-android">
        <Row label={t('clipper.settings.share')} value={t('clipper.settings.shareWhat')} hint={t('clipper.settings.shareHow')} />
      </SettingGroup>
    </div>
  );
}
