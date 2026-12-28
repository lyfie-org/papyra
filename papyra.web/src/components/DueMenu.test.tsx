// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import DueMenu from './DueMenu';

const hover = vi.hoisted(() => vi.fn());
vi.mock('../hooks/useDueCommand', () => ({
  useDueCommand: () => ({
    state: {
      command: { nodeKey: '1', start: 0, end: 4, phrase: '' },
      choices: [{ kind: 'tomorrow', date: '2026-11-21', time: null }, { kind: 'today', date: '2026-11-20', time: null }],
      active: 0,
    },
    pick: vi.fn(),
    hover,
  }),
}));

afterEach(cleanup);

describe('the due menu', () => {
  it('only follows a pointer that moves, not one it happens to open under', () => {
    render(<DueMenu editor={null} today="2026-11-20" />);
    const second = screen.getAllByRole('option', { hidden: true })[1];
    fireEvent.pointerEnter(second);
    fireEvent.mouseEnter(second);
    expect(hover).not.toHaveBeenCalled();
    fireEvent.pointerMove(second);
    expect(hover).toHaveBeenCalledWith(1);
  });
});
