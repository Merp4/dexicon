import { describe, expect, it } from 'vitest';
import { sameModelName } from './modelNames';

describe('sameModelName', () => {
  it.each([
    'embeddinggemma',
    'EmbeddingGemma:latest',
    'library/embeddinggemma',
    'registry.ollama.ai/library/embeddinggemma:latest',
  ])('matches %s to the listed name', (name) => {
    expect(sameModelName(name, 'embeddinggemma:latest')).toBe(true);
  });

  it.each(['org/embeddinggemma', 'hf.co/library/embeddinggemma', 'embeddinggemma:270m'])(
    'keeps %s apart',
    (name) => {
      expect(sameModelName(name, 'embeddinggemma:latest')).toBe(false);
    },
  );
});
