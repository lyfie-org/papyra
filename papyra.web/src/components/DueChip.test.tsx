// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import DueChip from './DueChip';

afterEach(cleanup);

const TODAY = '2026-11-20';

function setup(props: Partial<React.ComponentProps<typeof DueChip>> = {}) {
  const onChange = vi.fn();
  render(<DueChip due={null} dueTime={null} today={TODAY} item="Call the bank" onChange={onChange} {...props} />);
  return onChange;
}

describe('DueChip', () => {
  it('offers to add a date when there is none', () => {
    setup();
    expect(screen.getByRole('button', { name: 'Add a due date' })).toBeTruthy();
    expect(screen.queryByRole('dialog')).toBeNull();
  });

  it('says when it is due, in the fewest words, with the time', () => {
    setup({ due: '2026-11-21', dueTime: '14:30' });
    const chip = screen.getByRole('button', { name: /^Due Tomorrow 14:30\./ });
    expect(chip.textContent).toContain('Tomorrow 14:30');
  });

  it('says overdue in words, not only in colour', () => {
    setup({ due: '2026-11-19', dueTime: null });
    const chip = screen.getByRole('button', { name: /^Overdue, was due Yesterday\./ });
    expect(chip.textContent).toContain('Overdue · Yesterday');
    expect(chip.className).toContain('due-chip--overdue');
  });

  it('opens a labelled dialog with focus in the date field', () => {
    setup({ due: '2026-11-21' });
    fireEvent.click(screen.getByRole('button', { name: /Change the due date of Call the bank/ }));
    const dialog = screen.getByRole('dialog', { name: 'Due date for Call the bank' });
    expect(dialog).toBeTruthy();
    expect(document.activeElement).toBe(screen.getByLabelText('Date or time'));
  });

  it('understands what is typed, shows it, and sets it on Enter', () => {
    const onChange = setup();
    fireEvent.click(screen.getByRole('button', { name: 'Add a due date' }));
    const input = screen.getByLabelText('Date or time');
    fireEvent.change(input, { target: { value: 'fri 9am' } });
    expect(screen.getByRole('status').textContent).toBe('Due Nov 27 09:00');
    fireEvent.keyDown(input, { key: 'Enter' });
    expect(onChange).toHaveBeenCalledWith('2026-11-27', '09:00');
    expect(screen.queryByRole('dialog')).toBeNull();
  });

  it('says so when it does not understand, and will not set', () => {
    const onChange = setup();
    fireEvent.click(screen.getByRole('button', { name: 'Add a due date' }));
    fireEvent.change(screen.getByLabelText('Date or time'), { target: { value: 'banana' } });
    expect(screen.getByRole('status').textContent).toContain('Not understood');
    expect((screen.getByRole('button', { name: 'Set' }) as HTMLButtonElement).disabled).toBe(true);
    fireEvent.keyDown(screen.getByLabelText('Date or time'), { key: 'Enter' });
    expect(onChange).not.toHaveBeenCalled();
  });

  it('has quick picks', () => {
    const onChange = setup();
    fireEvent.click(screen.getByRole('button', { name: 'Add a due date' }));
    fireEvent.click(screen.getByRole('button', { name: 'Tomorrow' }));
    expect(onChange).toHaveBeenCalledWith('2026-11-21', null);
  });

  it('sets the date and time from the pickers', () => {
    const onChange = setup();
    fireEvent.click(screen.getByRole('button', { name: 'Add a due date' }));
    fireEvent.change(screen.getByLabelText('Date'), { target: { value: '2026-12-24' } });
    fireEvent.change(screen.getByLabelText('Time'), { target: { value: '18:15' } });
    fireEvent.click(screen.getByRole('button', { name: 'Set' }));
    expect(onChange).toHaveBeenCalledWith('2026-12-24', '18:15');
  });

  it('removes a date', () => {
    const onChange = setup({ due: '2026-11-21', dueTime: '09:00' });
    fireEvent.click(screen.getByRole('button', { name: /Change the due date/ }));
    fireEvent.click(screen.getByRole('button', { name: 'Remove the date' }));
    expect(onChange).toHaveBeenCalledWith(null, null);
  });

  it('closes on Escape and hands focus back to the chip', () => {
    setup({ due: '2026-11-21' });
    const chip = screen.getByRole('button', { name: /Change the due date/ });
    fireEvent.click(chip);
    fireEvent.keyDown(document, { key: 'Escape' });
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(document.activeElement).toBe(chip);
  });

  it('does nothing when disabled', () => {
    setup({ due: '2026-11-21', disabled: true });
    const chip = screen.getByRole('button', { name: /Change the due date/ }) as HTMLButtonElement;
    expect(chip.disabled).toBe(true);
  });
});
