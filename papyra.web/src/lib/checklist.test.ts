import { describe, expect, it } from 'vitest';
import { openCount, parseChecklist, itemLabel, parseChecklistLines, readItemText, setDueOnLine, setItemDue, setItemMark } from './checklist';

// The same body as ChecklistTests.Parse_ReadsItemsInOrder_AtAnyDepth_SkippingFencedCode (C#).
describe('parseChecklist', () => {
  const body = 'Shopping\n\n- [ ] milk\n- [x] bread ^ab12cd34\n  - [ ] oat milk\n* [X] eggs\n\n```\n- [ ] not an item\n```\n\n- [ ]\n- [ ] last';

  it('reads the items in order, at any depth, skipping fenced code and anchors', () => {
    const items = parseChecklist(body);
    expect(items.map((i) => i.text)).toEqual(['milk', 'bread', 'oat milk', 'eggs', 'last']);
    expect(items.map((i) => i.checked)).toEqual([false, true, false, true, false]);
    expect(items.map((i) => i.index)).toEqual([0, 1, 2, 3, 4]);
  });

  it('reads CRLF files the same', () => {
    expect(parseChecklist('- [ ] a\r\n- [x] b\r\n').map((i) => i.text)).toEqual(['a', 'b']);
  });

  it('is empty for no list', () => {
    expect(parseChecklist('just prose')).toEqual([]);
    expect(parseChecklist(null)).toEqual([]);
    expect(parseChecklist('')).toEqual([]);
  });

  it('counts what is still open', () => {
    expect(openCount(parseChecklist(body))).toBe(3);
  });
});

describe('the due token', () => {
  const cases: [string, string, string | null, string | null][] = [
    ['- [ ] Renew passport 📅 2026-11-05', 'Renew passport', '2026-11-05', null],
    ['- [ ] Call the bank 📅 2026-11-05 ⏰ 14:30', 'Call the bank', '2026-11-05', '14:30'],
    ['- [x] Call the bank 📅 2026-11-05 ⏰ 14:30 ^ab12cd34', 'Call the bank', '2026-11-05', '14:30'],
    ['- [ ] Call the bank 📅 2026-11-05 ^ab12cd34', 'Call the bank', '2026-11-05', null],
    ['- [ ] Pay rent   📅   2026-02-28  ⏰  09:05  ', 'Pay rent', '2026-02-28', '09:05'],
    ['- [ ] Leap day 📅 2028-02-29', 'Leap day', '2028-02-29', null],
    ['- [ ] Midnight 📅 2026-01-01 ⏰ 00:00', 'Midnight', '2026-01-01', '00:00'],
    ['- [ ] No such day 📅 2026-02-30', 'No such day 📅 2026-02-30', null, null],
    ['- [ ] Leap year only 📅 2027-02-29', 'Leap year only 📅 2027-02-29', null, null],
    ['- [ ] Month 13 📅 2026-13-01', 'Month 13 📅 2026-13-01', null, null],
    ['- [ ] Bad time 📅 2026-11-05 ⏰ 25:00', 'Bad time 📅 2026-11-05 ⏰ 25:00', null, null],
    ['- [ ] Bad minutes 📅 2026-11-05 ⏰ 12:60', 'Bad minutes 📅 2026-11-05 ⏰ 12:60', null, null],
    ['- [ ] Time alone ⏰ 14:30', 'Time alone ⏰ 14:30', null, null],
    ['- [ ] Short 📅 2026-1-5', 'Short 📅 2026-1-5', null, null],
    ['- [ ] Token first 📅 2026-11-05 and then words', 'Token first 📅 2026-11-05 and then words', null, null],
    ['- [ ] 📅 2026-11-05', '📅 2026-11-05', null, null],
    ['- [ ] Plain item', 'Plain item', null, null],
  ];

  it.each(cases)('%s', (line, text, due, time) => {
    const [item] = parseChecklist(line);
    expect(item.text).toBe(text);
    expect(item.due).toBe(due);
    expect(item.dueTime).toBe(time);
  });

  it('reads across nesting, fences and CRLF', () => {
    const body = '- [ ] a 📅 2026-11-05\r\n  - [x] b 📅 2026-11-06 ⏰ 08:00\r\n\r\n```\r\n- [ ] c 📅 2026-11-07\r\n```\r\n\r\n* [ ] d';
    const items = parseChecklist(body);
    expect(items.map((i) => i.text)).toEqual(['a', 'b', 'd']);
    expect(items.map((i) => i.due)).toEqual(['2026-11-05', '2026-11-06', null]);
    expect(items.map((i) => i.dueTime)).toEqual([null, '08:00', null]);
  });

  it('reads one line of text on its own', () => {
    expect(readItemText('milk 📅 2026-11-05 ⏰ 07:30 ^k1')).toEqual({ text: 'milk', due: '2026-11-05', dueTime: '07:30' });
  });
});

describe('parseChecklistLines', () => {
  it('gives each item its line and depth, skipping fences, and keeps CRLF lists readable', () => {
    const body = '- [ ] a 📅 2026-11-05\r\n    - [x] b\r\n\t- [ ] c\r\n```\r\n- [ ] no\r\n```\r\n- [ ]';
    const lines = parseChecklistLines(body);
    expect(lines.map((l) => [l.line, l.depth, l.checked, l.text])).toEqual([
      [0, 0, false, 'a'], [1, 1, true, 'b'], [2, 1, false, 'c'], [6, 0, false, ''],
    ]);
    expect(lines[0].due).toBe('2026-11-05');
  });

  it('numbers items like parseChecklist wherever both see an item', () => {
    const lines = parseChecklistLines('- [ ] a\n- [ ] b');
    expect(lines.map((l) => l.index)).toEqual([0, 1]);
  });
});

describe('setItemMark', () => {
  it('flips only the mark and keeps the due token, anchor and indent', () => {
    expect(setItemMark('  - [ ] Call 📅 2026-11-05 ⏰ 14:30 ^ab12cd34', true)).toBe('  - [x] Call 📅 2026-11-05 ⏰ 14:30 ^ab12cd34');
    expect(setItemMark('* [X] done 📅 2026-11-05', false)).toBe('* [ ] done 📅 2026-11-05');
  });
});

describe('itemLabel', () => {
  it('puts the due token back for display until a chip draws it', () => {
    expect(itemLabel({ text: 'milk', due: '2026-11-05', dueTime: '07:30' })).toBe('milk 📅 2026-11-05 ⏰ 07:30');
    expect(itemLabel({ text: 'milk', due: '2026-11-05' })).toBe('milk 📅 2026-11-05');
    expect(itemLabel({ text: 'milk' })).toBe('milk');
  });
});

describe('setItemDue', () => {
  const cases: [string, string | null, string | null, string][] = [
    ['- [ ] milk', '2026-11-05', null, '- [ ] milk 📅 2026-11-05'],
    ['- [ ] milk', '2026-11-05', '07:30', '- [ ] milk 📅 2026-11-05 ⏰ 07:30'],
    ['- [ ] milk 📅 2026-11-01', '2026-11-05', null, '- [ ] milk 📅 2026-11-05'],
    ['- [ ] milk 📅 2026-11-01 ⏰ 09:00', '2026-11-05', null, '- [ ] milk 📅 2026-11-05'],
    ['- [ ] milk 📅 2026-11-01 ⏰ 09:00', null, null, '- [ ] milk'],
    ['- [ ] milk 📅 2026-11-01', '2026-11-05', '10:00', '- [ ] milk 📅 2026-11-05 ⏰ 10:00'],
    ['- [x] milk ^ab12cd34', '2026-11-05', null, '- [x] milk 📅 2026-11-05 ^ab12cd34'],
    ['- [ ] milk 📅 2026-11-01 ^ab12cd34', '2026-11-05', '08:00', '- [ ] milk 📅 2026-11-05 ⏰ 08:00 ^ab12cd34'],
    ['- [ ] milk 📅 2026-11-01 ^ab12cd34', null, null, '- [ ] milk ^ab12cd34'],
    ['  - [ ] milk   ', '2026-11-05', null, '  - [ ] milk 📅 2026-11-05'],
    ['- [ ] milk\r', '2026-11-05', null, '- [ ] milk 📅 2026-11-05\r'],
    ['- [ ] fix 📅 2026-02-30', '2026-03-01', null, '- [ ] fix 📅 2026-03-01'],
  ];
  it.each(cases)('%s', (line, due, time, expected) => {
    expect(setItemDue(line, due, time)).toBe(expected);
  });

  it('round-trips through the parser', () => {
    const line = setItemDue('- [ ] Call the bank ^ab12cd34', '2026-11-05', '14:30');
    const [item] = parseChecklist(line);
    expect(item).toMatchObject({ text: 'Call the bank', due: '2026-11-05', dueTime: '14:30' });
    expect(setItemDue(line, null, null)).toBe('- [ ] Call the bank ^ab12cd34');
  });

  it('changes one line of a body and nothing else', () => {
    const body = 'Intro\n\n- [ ] a\n- [x] b 📅 2026-11-05\n\n```\n- [ ] c\n```';
    expect(setDueOnLine(body, 2, '2026-12-01', null)).toBe('Intro\n\n- [ ] a 📅 2026-12-01\n- [x] b 📅 2026-11-05\n\n```\n- [ ] c\n```');
    expect(setDueOnLine(body, 3, null, null)).toBe('Intro\n\n- [ ] a\n- [x] b\n\n```\n- [ ] c\n```');
    expect(setDueOnLine(body, 99, '2026-12-01', null)).toBe(body);
  });
});

