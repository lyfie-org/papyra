import { useAuth } from '../hooks/useAuth';
import { useActivityTask } from '../hooks/useBusy';
import { useTranscription } from '../hooks/useTranscription';
import { useT } from '../i18n/store';

export default function SpeechDownloadWatch() {
  const t = useT();
  const { user } = useAuth();
  const { data } = useTranscription(user?.role === 'Admin');
  const downloading = data?.state === 'downloading';
  useActivityTask(downloading ? t('speech.dock') : null, downloading && data.total > 0 ? data.done / data.total : null);
  return null;
}
