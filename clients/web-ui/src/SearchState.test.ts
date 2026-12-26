import { describe, expect, it } from 'vitest';
import type { Corpus } from './api';
import {
  CHARS_PER_HIT_PROBLEM, canSearch, charsPerHit, charsPerHitProblem, droppedScope, droppedScopeNotice, emptyDraft, knownScope,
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

  it('reads the name of the default chunk set as its corpus, so a promotion does not drop it', () => {
    expect(knownScope(['notes:default', 'docs'], corpora)).toEqual(['notes', 'docs']);
    expect(droppedScope(['notes:default', 'docs'], corpora)).toEqual([]);
    expect(toRequest({ ...emptyDraft, query: 'q', scope: ['notes:default', 'notes'] }, corpora).corpus).toEqual(['notes']);
    expect(toggleScope(['notes:default'], 'notes', false, corpora)).toEqual([]);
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
    expect(droppedScopeNotice(['gone'], 1)).toBe('gone was removed from the scope: no corpus or chunk set has that name now.');
    expect(droppedScopeNotice(['a', 'docs:fine'], 0)).toBe(
      'a, docs:fine were removed from the scope: no corpus or chunk set has those names now. The scope is now All corpora.',
    );
  });
});
