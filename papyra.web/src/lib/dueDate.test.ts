import { describe, expect, it } from 'vitest';
import { dueLens, dueWords, parseDueInput } from './dueDate';

const TODAY = '2026-11-20';

describe('parseDueInput', () => {
  const cases: [string, string | null, string | null][] = [
    ['today', '2026-11-20', null],
    ['tonight', '2026-11-20', null],
    ['tomorrow', '2026-11-21', null],
    ['tmrw', '2026-11-21', null],
    ['yesterday', '2026-11-19', null],
    ['3d', '2026-11-23', null],
    ['in 3 days', '2026-11-23', null],
    ['1 day', '2026-11-21', null],
    ['2w', '2026-12-04', null],
    ['next week', '2026-11-27', null],
    ['fri', '2026-11-27', null],
    ['friday', '2026-11-27', null],
    ['next fri', '2026-11-27', null],
    ['mon', '2026-11-23', null],
    ['sun', '2026-11-22', null],
    ['dec 24', '2026-12-24', null],
    ['24 dec', '2026-12-24', null],
    ['December 24th', '2026-12-24', null],
    ['nov 20', '2026-11-20', null],
    ['nov 5', '2027-11-05', null],
    ['feb 29', '2028-02-29', null],
    ['2026-12-24', '2026-12-24', null],
    ['fri 14:30', '2026-11-27', '14:30'],
    ['tomorrow 9am', '2026-11-21', '09:00'],
    ['tomorrow at 9:30pm', '2026-11-21', '21:30'],
    ['3d 8:05', '2026-11-23', '08:05'],
    ['9am', '2026-11-20', '09:00'],
    ['12am', '2026-11-20', '00:00'],
    ['12pm', '2026-11-20', '12:00'],
    ['14:30', '2026-11-20', '14:30'],
    ['  Fri   2PM ', '2026-11-27', '14:00'],
  ];
  it.each(cases)('%s', (text, date, time) => {
    expect(parseDueInput(text, TODAY)).toEqual({ date, time });
  });

  it.each(['', '   ', 'banana', 'feb 30', 'nov 31', '25:00', '13pm', '0am', '9:75', '2026-13-01', '14', 'week', 'fr'])(
    'does not understand "%s"', (text) => {
      expect(parseDueInput(text, TODAY)).toBeNull();
    },
  );

  it('rolls a weekday forward from today itself, a week on', () => {
    expect(parseDueInput('fri', '2026-11-20')?.date).toBe('2026-11-27');
    expect(parseDueInput('sat', '2026-11-20')?.date).toBe('2026-11-21');
  });

  it('carries a month-day over the new year', () => {
    expect(parseDueInput('jan 3', '2026-12-30')?.date).toBe('2027-01-03');
  });
});

describe('dueLens and dueWords', () => {
  it('sorts a day into the lens it belongs in', () => {
    expect(dueLens('2026-11-19', TODAY)).toBe('overdue');
    expect(dueLens('2026-10-01', TODAY)).toBe('overdue');
    expect(dueLens('2026-11-20', TODAY)).toBe('today');
    expect(dueLens('2026-11-21', TODAY)).toBe('week');
    expect(dueLens('2026-11-27', TODAY)).toBe('week');
    expect(dueLens('2026-11-28', TODAY)).toBe('later');
  });

  it('says a day in the fewest words', () => {
    expect(dueWords('2026-11-20', TODAY)).toEqual({ kind: 'today' });
    expect(dueWords('2026-11-21', TODAY)).toEqual({ kind: 'tomorrow' });
    expect(dueWords('2026-11-19', TODAY)).toEqual({ kind: 'yesterday' });
    expect(dueWords('2026-11-24', TODAY, 'en')).toEqual({ kind: 'weekday', text: 'Tuesday' });
    expect(dueWords('2026-12-24', TODAY, 'en')).toEqual({ kind: 'date', text: 'Dec 24' });
    expect(dueWords('2027-01-05', TODAY, 'en')).toEqual({ kind: 'date', text: 'Jan 5 2027' });
    expect(dueWords('2026-11-13', TODAY, 'en')).toEqual({ kind: 'date', text: 'Nov 13' });
  });
});
