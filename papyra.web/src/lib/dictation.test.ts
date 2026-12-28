import { describe, expect, it } from 'vitest';
import { IDLE_MS, MAX_MS, MIN_MS, PAUSE_MS, nextCut } from './dictation';

describe('nextCut', () => {
  it('sends what was said at the first pause long enough', () => {
    expect(nextCut({ heard: true, quietMs: PAUSE_MS - 100, lengthMs: 3000 })).toBeNull();
    expect(nextCut({ heard: true, quietMs: PAUSE_MS, lengthMs: 3000 })).toBe('send');
    expect(nextCut({ heard: true, quietMs: PAUSE_MS, lengthMs: MIN_MS - 100 })).toBeNull();
  });

  it('does not wait for ever for someone who never pauses', () => {
    expect(nextCut({ heard: true, quietMs: 0, lengthMs: MAX_MS })).toBe('send');
  });

  it('throws silence away without sending it', () => {
    expect(nextCut({ heard: false, quietMs: IDLE_MS - 100, lengthMs: IDLE_MS - 100 })).toBeNull();
    expect(nextCut({ heard: false, quietMs: IDLE_MS, lengthMs: IDLE_MS })).toBe('drop');
  });
});
