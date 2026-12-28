import { addDays, compareDays, daysBetween, daysInMonth, isDay, shortDate, weekday, weekdayName, type Day } from './journalDay';

export interface DueInput {
  date: Day | null;
  time: string | null;
}

export type DueWords =
  | { kind: 'today' | 'tomorrow' | 'yesterday' }
  | { kind: 'weekday' | 'date'; text: string };

const WEEKDAYS = ['sunday', 'monday', 'tuesday', 'wednesday', 'thursday', 'friday', 'saturday'];
const MONTHS = ['january', 'february', 'march', 'april', 'may', 'june', 'july', 'august', 'september', 'october', 'november', 'december'];

function nameIndex(word: string, names: string[]): number {
  if (word.length < 3) return -1;
  return names.findIndex((n) => n.startsWith(word));
}

function pad(n: number): string {
  return String(n).padStart(2, '0');
}

function clock(hours: number, minutes: number): string | null {
  if (hours < 0 || hours > 23 || minutes < 0 || minutes > 59) return null;
  return `${pad(hours)}:${pad(minutes)}`;
}

function takeTime(text: string): { rest: string; time: string | null } | null {
  const m = /(?:^|\s)(?:at\s+)?(\d{1,2})(?::(\d{2}))?\s*(am|pm)(?=\s|$)|(?:^|\s)(?:at\s+)?(\d{1,2}):(\d{2})(?=\s|$)/.exec(text);
  if (!m) return { rest: text, time: null };
  let hours: number;
  let minutes: number;
  if (m[3]) {
    hours = Number(m[1]);
    minutes = Number(m[2] ?? 0);
    if (hours < 1 || hours > 12) return null;
    if (m[3] === 'pm' && hours !== 12) hours += 12;
    if (m[3] === 'am' && hours === 12) hours = 0;
  } else {
    hours = Number(m[4]);
    minutes = Number(m[5]);
  }
  const time = clock(hours, minutes);
  if (time === null) return null;
  return { rest: (text.slice(0, m.index) + ' ' + text.slice(m.index + m[0].length)).replace(/\s+/g, ' ').trim(), time };
}

function monthDay(month: number, date: number, today: Day): Day | null {
  if (month < 1 || month > 12 || date < 1) return null;
  const year = Number(today.slice(0, 4));
  for (const y of [year, year + 1, year + 2, year + 3, year + 4]) {
    if (date > daysInMonth(y, month)) continue;
    const candidate = `${String(y).padStart(4, '0')}-${pad(month)}-${pad(date)}`;
    if (compareDays(candidate, today) >= 0) return candidate;
  }
  return null;
}

function dayFrom(text: string, today: Day): Day | null {
  const q = text.trim();
  if (isDay(q)) return q;
  if (q === 'today' || q === 'tonight') return today;
  if (q === 'tomorrow' || q === 'tmrw' || q === 'tom') return addDays(today, 1);
  if (q === 'yesterday') return addDays(today, -1);

  const span = /^(?:in\s+)?(\d{1,3})\s*(d|day|days|w|wk|wks|week|weeks)$/.exec(q);
  if (span) return addDays(today, Number(span[1]) * (span[2].startsWith('w') ? 7 : 1));

  const named = /^(?:next\s+|on\s+|this\s+)?([a-z]{3,9})$/.exec(q);
  if (named) {
    if (named[1] === 'week' && q.startsWith('next')) return addDays(today, 7);
    const idx = nameIndex(named[1], WEEKDAYS);
    if (idx >= 0) {
      let ahead = (idx - weekday(today) + 7) % 7;
      if (ahead === 0) ahead = 7;
      return addDays(today, ahead);
    }
  }

  const monthFirst = /^([a-z]{3,9})\.?\s+(\d{1,2})(?:st|nd|rd|th)?$/.exec(q);
  if (monthFirst) {
    const m = nameIndex(monthFirst[1], MONTHS);
    if (m >= 0) return monthDay(m + 1, Number(monthFirst[2]), today);
  }
  const dayFirst = /^(\d{1,2})(?:st|nd|rd|th)?\s+([a-z]{3,9})\.?$/.exec(q);
  if (dayFirst) {
    const m = nameIndex(dayFirst[2], MONTHS);
    if (m >= 0) return monthDay(m + 1, Number(dayFirst[1]), today);
  }
  return null;
}

export function parseDueInput(text: string, today: Day): DueInput | null {
  const q = text.trim().toLowerCase().replace(/\s+/g, ' ');
  if (!q) return null;
  const withTime = takeTime(q);
  if (withTime === null) return null;
  if (withTime.rest === '') return withTime.time ? { date: today, time: withTime.time } : null;
  const date = dayFrom(withTime.rest, today);
  return date === null ? null : { date, time: withTime.time };
}

export function dueWords(due: Day, today: Day, locale?: string): DueWords {
  const diff = daysBetween(today, due);
  if (diff === 0) return { kind: 'today' };
  if (diff === 1) return { kind: 'tomorrow' };
  if (diff === -1) return { kind: 'yesterday' };
  if (diff > 1 && diff < 7) return { kind: 'weekday', text: weekdayName(due, locale) };
  const sameYear = due.slice(0, 4) === today.slice(0, 4);
  const text = shortDate(due, locale);
  return { kind: 'date', text: sameYear ? text : `${text} ${due.slice(0, 4)}` };
}

export const DUE_LENSES = ['overdue', 'today', 'week', 'later'] as const;
export type DueLens = (typeof DUE_LENSES)[number];

export function dueLens(due: Day, today: Day): DueLens {
  const diff = daysBetween(today, due);
  if (diff < 0) return 'overdue';
  if (diff === 0) return 'today';
  return diff <= 7 ? 'week' : 'later';
}
