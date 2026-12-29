import { useEffect, useRef } from 'react';
import { useNavigate } from 'react-router-dom';
import { useSyncState } from '../hooks/useSync';
import { useT } from '../i18n/store';
import { setSync } from '../lib/syncStatus';
import { useToast } from '../lib/toastContext';

const NOTICE_MS = 12_000;

export default function UnsentWatch({ onOpen }: { onOpen: () => void }) {
  const t = useT();
  const { toast } = useToast();
  const navigate = useNavigate();
  const { attention, keptInHistory } = useSyncState();
  const seen = useRef(0);

  useEffect(() => {
    if (attention > seen.current) toast(t('unsent.notice'), { label: t('unsent.notice.action'), onClick: onOpen }, NOTICE_MS);
    seen.current = attention;
  }, [attention, onOpen, t, toast]);

  useEffect(() => {
    if (!keptInHistory) return;
    setSync({ keptInHistory: null });
    toast(
      t('unsent.keptInHistory', { name: keptInHistory.title.trim() || t('unsent.untitled') }),
      { label: t('unsent.keptInHistory.action'), onClick: () => navigate(`/note/${encodeURIComponent(keptInHistory.id)}`) },
      NOTICE_MS,
    );
  }, [keptInHistory, navigate, t, toast]);

  return null;
}
