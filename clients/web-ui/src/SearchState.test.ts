import { describe, expect, it } from 'vitest';
import type { Corpus } from './api';
import {
  CHARS_PER_HIT_PROBLEM, canSearch, charsPerHit, charsPerHitProblem, droppedScope, droppedScopeNotice, scopeEntriesNamed, emptyDraft, knownScope,
  toRequest, toggleScope,
} from './searchState';

const corpora = [
  { id: 'c1', name: 'docs', chunkSets: [{ name: 'default', isDefault: true }] },
  { id: 'c2', name: 'notes', chunkSets: [{ name: 'default', isDefault: true }, { name: 'fine', isDefault: false }] },
] as unknown as Corpus[];

describe('characters per hit', () => {
  it.each([
    ['', null],
    ['   ', null],
    ['0', 0],
    ['800', 800],
    [' 800 ', 800],
    ['100000', 100000],
  ])('reads %j as %j, which is a valid entry', (text, expected) => {
    expect(charsPerHit(text)).toBe(expected);
    expect(charsPerHitProblem(text)).toBeNull();
  });

  it.each(['-5', '0.9', '-0.5', '1e400', '1e3', '100001', 'abc', '+5', '5.0', '0x10'])(
    'rejects %j, which would otherwise be sent as another number or as whole chunks',
    (text) => {
      expect(charsPerHit(text)).toBeNull();
      expect(charsPerHitProblem(text)).toBe(CHARS_PER_HIT_PROBLEM);
    },
  );

  it.each(['-5', '0.9', '-0.5', '1e400', '100001'])('does not allow a search with %j', (text) => {
    expect(canSearch({ ...emptyDraft, query: 'q', maxChars: text })).toBe(false);
  });

  it('allows a search with an empty or valid entry', () => {
    expect(canSearch({ ...emptyDraft, query: 'q', maxChars: '' })).toBe(true);
    expect(canSearch({ ...emptyDraft, query: 'q', maxChars: '0' })).toBe(true);
  });

  it('sends no limit for an invalid entry', () => {
    expect('maxCharsPerHit' in toRequest({ ...emptyDraft, query: 'q', maxChars: '-5' }, corpora)).toBe(false);
  });
});

describe('a kept scope', () => {
  it('drops the entries whose corpus is gone, and names them', () => {
    expect(knownScope(['docs', 'gone', 'notes:fine'], corpora)).toEqual(['docs', 'notes:fine']);
    expect(droppedScope(['docs', 'gone', 'notes:old'], corpora)).toEqual(['gone', 'notes:old']);
  });

  it('is not pruned while the corpus list has not loaded, because an empty list then means unknown', () => {
    expect(knownScope(['docs', 'gone'], [], false)).toEqual(['docs', 'gone']);
    expect(droppedScope(['docs', 'gone'], [], false)).toEqual([]);
    expect(toRequest({ ...emptyDraft, query: 'q', scope: ['docs'] }, [], false).corpus).toEqual(['docs']);
  });

  it('keeps an entry through a toggle while the list has not loaded', () => {
    expect(toggleScope(['docs'], 'notes', true, [], false)).toEqual(['docs', 'notes']);
  });

  it('names what was removed, and says the scope is then All corpora when nothing is left', () => {
    expect(droppedScopeNotice(['gone'], 1)).toBe('The corpus gone no longer exists and was removed from the scope.');
    expect(droppedScopeNotice(['a', 'b'], 0)).toBe(
      'The corpora a, b no longer exist and were removed from the scope. The scope is now All corpora.',
    );
  });

  it('names a chunk set as one, and a mixed list as both', () => {
    expect(scopeEntriesNamed(['docs:fine'])).toBe('the chunk set docs:fine');
    expect(scopeEntriesNamed(['docs:fine', 'notes:big'])).toBe('the chunk sets docs:fine, notes:big');
    expect(scopeEntriesNamed(['docs', 'notes:big'])).toBe('the corpora and chunk sets docs, notes:big');
  });
});
