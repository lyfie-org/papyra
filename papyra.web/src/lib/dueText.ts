import type { useT } from '../i18n/store';
import { dueWords, type DueWords } from './dueDate';
import { exactDate, type Day } from './journalDay';

type Translate = ReturnType<typeof useT>;

export function dueText(words: DueWords, t: Translate): string {
  switch (words.kind) {
    case 'today': return t('todo.due.today');
    case 'tomorrow': return t('todo.due.tomorrow');
    case 'yesterday': return t('todo.due.yesterday');
    default: return words.text;
  }
}

export function dueWhen(due: Day, time: string | null, today: Day, t: Translate): string {
  const day = dueText(dueWords(due, today), t);
  return time ? `${day} ${time}` : day;
}

export function dueExact(due: Day, time: string | null, locale?: string): string {
  const day = exactDate(due, locale);
  return time ? `${day}, ${time}` : day;
}
