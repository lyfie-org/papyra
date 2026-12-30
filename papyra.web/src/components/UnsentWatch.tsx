import { useEffect, useRef } from 'react';
import { useNavigate } from 'react-router-dom';
import { useSyncState } from '../hooks/useSync';
import { useT } from '../i18n/store';
import { setSync, type MergeKind } from '../lib/syncStatus';
import { useToast } from '../lib/toastContext';

const NOTICE_MS = 12_000;
const QUIET_FOR_MS = 5 * 60_000;

const WORDS = {
  merged: ['merge.merged', 'merge.merged.action'],
  kept_both: ['merge.keptBoth', 'merge.keptBoth.action'],
  restored: ['merge.restored', 'merge.restored.action'],
  trashed: ['merge.trashed', 'merge.trashed.action'],
} as const satisfies Record<MergeKind, readonly [string, string]>;

export default function UnsentWatch({ onOpen }: { onOpen: () => void }) {
  const t = useT();
  const { toast } = useToast();
  const navigate = useNavigate();
  const { attention, keptInHistory, merges, syncing } = useSyncState();
  const seen = useRef(0);
  const told = useRef(new Map<string, number>());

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

  useEffect(() => {
    if (merges.length === 0 || syncing) return;
    setSync({ merges: [] });
    const now = Date.now();
    const news = merges.filter(({ id, what }) => {
      const last = told.current.get(`${id}|${what}`) ?? 0;
      if (now - last < QUIET_FOR_MS) return false;
      told.current.set(`${id}|${what}`, now);
      return true;
    });
    const notes = new Set(news.map((m) => m.id));
    if (notes.size > 1) {
      toast(t('merge.many', { count: notes.size }), undefined, NOTICE_MS);
      return;
    }
    const last = news.at(-1);
    if (!last) return;
    const [message, action] = WORDS[last.what];
    const note = `/note/${encodeURIComponent(last.id)}`;
    const to = last.what === 'trashed' ? '/trash' : last.what === 'merged' ? `${note}?history` : note;
    toast(t(message, { name: last.title.trim() || t('unsent.untitled') }), { label: t(action), onClick: () => navigate(to) }, NOTICE_MS);
  }, [merges, syncing, navigate, t, toast]);

  return null;
}
