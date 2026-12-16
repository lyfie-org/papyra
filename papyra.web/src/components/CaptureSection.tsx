import { Link } from 'react-router-dom';
import { useT, type MessageKey } from '../i18n/store';
import { useCapture, useSaveCapture, useUndoCapture, type Captured, type CaptureChannel, type CapturePlace, type CaptureTarget } from '../hooks/useCapture';
import { CHANNEL_NAMES, type ChatChannel } from '../hooks/useChannels';
import { useJournalEnabled } from '../hooks/useJournal';
import { useNotes } from '../hooks/useNotes';
import { relativeTime } from '../lib/history';
import BusyButton from './BusyButton';
import CopyButton from './CopyButton';

const PLACES: Record<CapturePlace, MessageKey> = {
  inbox: 'capture.where.inbox', todo: 'capture.where.todo', journal: 'capture.where.journal',
  note: 'capture.where.note', clip: 'capture.where.clip',
};

const HELP: [MessageKey, MessageKey][] = [
  ['capture.help.todoSay', 'capture.help.todoDoes'],
  ['capture.help.journalSay', 'capture.help.journalDoes'],
  ['capture.help.noteSay', 'capture.help.noteDoes'],
  ['capture.help.todaySay', 'capture.help.todayDoes'],
  ['capture.help.linkSay', 'capture.help.linkDoes'],
  ['capture.help.photoSay', 'capture.help.photoDoes'],
  ['capture.help.voiceSay', 'capture.help.voiceDoes'],
];

export default function CaptureSection({ channel }: { channel: ChatChannel }) {
  const t = useT();
  const entry = useCapture().data?.channels.find(c => c.channel === channel);
  const save = useSaveCapture(channel);
  if (!entry?.serverOn) return null;

  const name = CHANNEL_NAMES[channel];
  const accept = save.isPending && save.variables?.accept !== undefined ? save.variables.accept : entry.accept;
  const unsuitable = entry.problem === 'topic_unsuitable';
  const heading = `capture-${channel}`;

  return (
    <section className="capture" aria-labelledby={heading}>
      <h3 id={heading} className="capture__title">{t('capture.title', { name })}</h3>
      {!entry.linked ? (
        <p className="channel-step__text">{t(entry.problem === 'needs_direct' ? 'capture.needsDirect' : 'capture.needsOn')}</p>
      ) : (
        <>
          <label className="settings__field settings__field--inline">
            <input type="checkbox" role="switch" className="switch" checked={accept} disabled={unsuitable && !accept}
              onChange={e => save.mutate({ accept: e.target.checked })} />
            <span>{t('capture.accept')}</span>
          </label>
          {unsuitable && <p className="capture__warn">{t('capture.topicUnsuitable')}</p>}
          {save.isError && <p className="settings__error" role="alert">{save.error.message}</p>}
          {accept && <Choices entry={entry} />}
        </>
      )}
      {entry.recent.length > 0 && <Recent items={entry.recent} />}
    </section>
  );
}

function Choices({ entry }: { entry: CaptureChannel }) {
  const t = useT();
  const save = useSaveCapture(entry.channel);
  const journal = useJournalEnabled();
  const lists = (useNotes().data ?? []).filter(
    n => n.kind === 'todo' && !n.trashed && !n.archived && (!n.secure || n.id === entry.todoNoteId));
  const name = CHANNEL_NAMES[entry.channel];
  const target = save.isPending && save.variables?.target ? save.variables.target : entry.target;
  const list = save.isPending && save.variables?.todoNoteId !== undefined ? save.variables.todoNoteId : entry.todoNoteId;
  const topic = entry.channel === 'ntfy' ? entry.sendTo?.split('/').pop() : undefined;

  return (
    <>
      {entry.problem === 'unreachable' && <p className="capture__warn" role="status">{t('capture.problem.unreachable', { name })}</p>}
      {entry.problem === 'refused' && (
        <p className="capture__warn" role="status">
          {t(entry.channel === 'discord' ? 'capture.problem.refusedDiscord' : 'capture.problem.refusedNtfy')}
        </p>
      )}

      {entry.channel === 'telegram' && <p className="channel-step__text">{t('capture.send.telegram')}</p>}
      {entry.channel === 'discord' && (
        <p className="channel-step__text">
          {t('capture.send.discord', { bot: entry.sendTo ?? 'Papyra' })} {t('capture.send.discordOffline')}
        </p>
      )}
      {topic && (
        <div className="channel-step">
          <p className="channel-step__text">{t('capture.send.ntfy')}</p>
          <div className="channel-code">
            <code>{topic}</code>
            <CopyButton text={topic} label={t('capture.send.copyTopic')} />
          </div>
        </div>
      )}

      <label className="settings__field">{t('capture.target.label')}
        <select className="settings__select" value={target}
          onChange={e => save.mutate({ target: e.target.value as CaptureTarget })}>
          <option value="inbox">{t('capture.target.inbox')}</option>
          {(journal || target === 'journal') && <option value="journal">{t('capture.target.journal')}</option>}
          <option value="todo">{t('capture.target.todo')}</option>
        </select>
      </label>
      <label className="settings__field">{t('capture.list.label')}
        <select className="settings__select" value={lists.some(n => n.id === list) ? list ?? '' : ''}
          onChange={e => save.mutate({ todoNoteId: e.target.value })}>
          <option value="">{t('capture.list.auto')}</option>
          {lists.map(n => <option key={n.id} value={n.id}>{n.title || t('capture.list.untitled')}</option>)}
        </select>
      </label>
      {save.isError && <p className="settings__error" role="alert">{save.error.message}</p>}

      <h4 className="capture__subtitle">{t('capture.help.title')}</h4>
      <dl className="capture__help">
        {HELP.map(([say, does]) => [<dt key={say}>{t(say)}</dt>, <dd key={does}>{t(does)}</dd>])}
      </dl>
    </>
  );
}

function Recent({ items }: { items: Captured[] }) {
  const t = useT();
  const undo = useUndoCapture();

  return (
    <>
      <h4 className="capture__subtitle">{t('capture.recent.title')}</h4>
      <ul className="capture__recent">
        {items.map(item => {
          const where = t(PLACES[item.where]);
          const when = relativeTime(new Date(item.at));
          const to = item.day ? `/journal/${item.day}` : item.noteId ? `/note/${encodeURIComponent(item.noteId)}` : null;
          return (
            <li key={item.id} className="capture__item">
              <time dateTime={item.at}>{when}</time>
              {to && !item.undone ? <Link to={to}>{where}</Link> : <span>{where}</span>}
              {item.undone && <span className="capture__done">{t('capture.undone')}</span>}
              {item.canUndo && (
                <BusyButton type="button" className="settings__btn settings__btn--quiet" aria-label={t('capture.undoLabel', { where, when })}
                  busy={undo.isPending && undo.variables === item.id} busyLabel={t('capture.undoing')}
                  onClick={() => undo.mutate(item.id)}>
                  {t('capture.undo')}
                </BusyButton>
              )}
            </li>
          );
        })}
      </ul>
      <div aria-live="polite">
        {undo.data && !undo.data.ok && <p className="settings__error">{undo.data.message}</p>}
        {undo.isError && <p className="settings__error">{undo.error.message}</p>}
      </div>
    </>
  );
}
