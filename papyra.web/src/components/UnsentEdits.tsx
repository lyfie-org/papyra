import { useCallback, useEffect, useRef, useState } from 'react';
import { createPortal } from 'react-dom';
import { useQueryClient } from '@tanstack/react-query';
import { X } from 'lucide-react';
import BusyButton from './BusyButton';
import { useDialogFocus } from '../hooks/useDialogFocus';
import { useSyncState } from '../hooks/useSync';
import { getLocale, useT } from '../i18n/store';
import { useConfirm } from '../lib/confirmContext';
import { useToast } from '../lib/toastContext';
import { discardUnsent, listUnsent, retryUnsent, type UnsentItem } from '../lib/unsent';
import './UnsentEdits.css';

export default function UnsentEdits({ onClose }: { onClose: () => void }) {
  const t = useT();
  const ref = useRef<HTMLDivElement | null>(null);
  useDialogFocus(ref);
  const queryClient = useQueryClient();
  const confirm = useConfirm();
  const { toast } = useToast();
  const { pending, attention } = useSyncState();
  const [items, setItems] = useState<UnsentItem[] | null>(null);

  const reload = useCallback(async () => setItems(await listUnsent().catch(() => [])), []);
  useEffect(() => {
    let current = true;
    void listUnsent().catch(() => []).then((next) => { if (current) setItems(next); });
    return () => { current = false; };
  }, [pending, attention]);

  const nameOf = (item: UnsentItem) => {
    if (item.kind === 'journal') return t('unsent.journalDay', { date: item.id });
    return item.title || t(item.hidden ? 'unsent.lockedNote' : 'unsent.untitled');
  };

  const whyOf = (item: UnsentItem) => {
    const { refused } = item;
    if (!refused) return t('unsent.waiting');
    if (refused.status === 413) return t('unsent.why.tooLarge');
    if (refused.status === 412) return t('unsent.why.changed');
    return refused.reason ?? t('unsent.why.other', { status: refused.status });
  };

  const changed = async (item: UnsentItem) => {
    await reload();
    void queryClient.invalidateQueries({ queryKey: [item.kind === 'note' ? 'notes' : 'journal'] });
  };

  const copy = async (item: UnsentItem) => {
    try {
      await navigator.clipboard.writeText(item.text ?? '');
      toast(t('unsent.copied'));
    } catch {
      toast(t('unsent.copyFailed'));
    }
  };

  const discard = async (item: UnsentItem) => {
    if (!(await confirm({
      title: t('unsent.discard.title'),
      body: t('unsent.discard.body', { name: nameOf(item) }),
      confirmLabel: t('unsent.discard'),
      destructive: true,
    }))) return;
    await discardUnsent(item.kind, item.id);
    await changed(item);
  };

  return createPortal(
    <div
      className="unsent"
      onMouseDown={(e) => { if (e.target === e.currentTarget) onClose(); }}
      onKeyDown={(e) => { if (e.key === 'Escape') { e.stopPropagation(); onClose(); } }}
    >
      <div ref={ref} className="unsent__card" role="dialog" aria-modal="true" aria-labelledby="unsent-title">
        <header className="unsent__head">
          <h2 id="unsent-title" className="unsent__title">{t('unsent.title')}</h2>
          <button type="button" className="unsent__close" aria-label={t('unsent.close')} onClick={onClose}><X size={18} /></button>
        </header>
        <p className="unsent__lede">{t(items?.length === 0 ? 'unsent.none' : 'unsent.lede')}</p>
        {items && items.length > 0 && (
          <ul className="unsent__list">
            {items.map((item) => (
              <li key={`${item.kind}:${item.id}`} className={`unsent__item${item.refused ? ' unsent__item--refused' : ''}`}>
                <p className="unsent__name">{nameOf(item)}</p>
                <p className="unsent__why">{whyOf(item)}</p>
                <p className="unsent__why">
                  {t('unsent.typed', {
                    when: new Date(item.queuedAt).toLocaleString(getLocale(), { dateStyle: 'medium', timeStyle: 'short' }),
                  })}
                </p>
                {item.hidden && <p className="unsent__why">{t('unsent.openVault')}</p>}
                <div className="unsent__actions">
                  <BusyButton type="button" className="unsent__btn" busyLabel={t('unsent.sending')}
                    aria-label={t('unsent.retryNamed', { name: nameOf(item) })}
                    onClick={() => retryUnsent(item.kind, item.id).then(() => changed(item))}>
                    {t('unsent.retry')}
                  </BusyButton>
                  {item.text !== null && (
                    <button type="button" className="unsent__btn" aria-label={t('unsent.copyNamed', { name: nameOf(item) })}
                      onClick={() => void copy(item)}>
                      {t('unsent.copy')}
                    </button>
                  )}
                  <button type="button" className="unsent__btn" aria-label={t('unsent.discardNamed', { name: nameOf(item) })}
                    onClick={() => void discard(item)}>
                    {t('unsent.discard')}
                  </button>
                </div>
              </li>
            ))}
          </ul>
        )}
      </div>
    </div>,
    document.body,
  );
}
