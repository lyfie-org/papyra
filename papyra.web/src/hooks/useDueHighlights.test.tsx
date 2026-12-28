// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, waitFor } from '@testing-library/react';
import { useRef } from 'react';
import { useDueHighlights } from './useDueHighlights';

class FakeHighlight {
  ranges: Range[];
  constructor(...ranges: Range[]) { this.ranges = ranges; }
}

const registry = new Map<string, FakeHighlight>();

beforeEach(() => {
  registry.clear();
  vi.stubGlobal('Highlight', FakeHighlight);
  vi.stubGlobal('CSS', { highlights: registry });
});
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

function Editor({ today }: { today: string }) {
  const ref = useRef<HTMLDivElement>(null);
  useDueHighlights(ref, today);
  return (
    <div ref={ref}>
      <ul>
        <li className="luthor-list-item-unchecked">Renew passport 📅 2026-11-19</li>
        <li className="luthor-list-item-unchecked">Call the bank 📅 2026-11-20 ⏰ 14:30</li>
        <li className="luthor-list-item-unchecked">Book dentist 📅 2026-11-25</li>
        <li className="luthor-list-item-checked">Old thing 📅 2026-11-01</li>
        <li className="luthor-list-item-unchecked">Not at the end 📅 2026-11-20 and more words</li>
        <li className="luthor-list-item-unchecked">Not a date 📅 2026-02-30</li>
      </ul>
      <p>A paragraph 📅 2026-11-19 outside a list</p>
    </div>
  );
}

describe('useDueHighlights', () => {
  it('marks the token at the end of a list item by how soon it is, and only there', async () => {
    render(<Editor today="2026-11-20" />);
    await waitFor(() => expect(registry.size).toBe(3));
    const text = (name: string) => registry.get(name)!.ranges.map((r) => r.toString());
    expect(text('papyra-due-overdue')).toEqual(['📅 2026-11-19']);
    expect(text('papyra-due-today')).toEqual(['📅 2026-11-20 ⏰ 14:30']);
    expect(text('papyra-due').sort()).toEqual(['📅 2026-11-01', '📅 2026-11-25']);
  });

  it('lets go of its highlights when the editor goes away', async () => {
    const view = render(<Editor today="2026-11-20" />);
    await waitFor(() => expect(registry.size).toBe(3));
    view.unmount();
    expect(registry.size).toBe(0);
  });

  it('does nothing in a browser without the highlight API', () => {
    vi.stubGlobal('CSS', {});
    expect(() => render(<Editor today="2026-11-20" />)).not.toThrow();
    expect(registry.size).toBe(0);
  });
});
