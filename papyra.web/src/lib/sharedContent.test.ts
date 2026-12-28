import { describe, expect, it } from 'vitest';
import { readShared } from './sharedContent';

const read = (query: Record<string, string>) => readShared(new URLSearchParams(query));

describe('readShared', () => {
  it('takes a link sent as a link', () => {
    expect(read({ title: 'A story', url: 'https://a.example/x' })).toEqual({ url: 'https://a.example/x', title: 'A story', text: '' });
  });

  it('finds the link Android puts in the text', () => {
    expect(read({ title: 'A story', text: 'https://a.example/x' })).toEqual({ url: 'https://a.example/x', title: 'A story', text: '' });
  });

  it('keeps highlighted words as a quote beside their link', () => {
    expect(read({ text: '“Rain is likely.”\n https://a.example/x' })).toEqual({ url: 'https://a.example/x', title: '', text: 'Rain is likely.' });
  });

  it('does not take the full stop after a link as part of it', () => {
    expect(read({ text: 'See https://a.example/x.' }).url).toBe('https://a.example/x');
  });

  it('accepts a link that arrives as the title', () => {
    expect(read({ title: 'https://a.example/x' })).toEqual({ url: 'https://a.example/x', title: '', text: '' });
  });

  it('keeps plain words with no link', () => {
    expect(read({ title: 'Idea', text: 'Plant the beans' })).toEqual({ url: null, title: 'Idea', text: 'Plant the beans' });
  });

  it('refuses anything but a web link as the link', () => {
    expect(read({ url: 'javascript:alert(1)' }).url).toBeNull();
  });

  it('has nothing when nothing was shared', () => {
    expect(read({})).toEqual({ url: null, title: '', text: '' });
  });
});
