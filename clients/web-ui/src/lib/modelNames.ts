/**
 * The name Ollama lists a model under, by the rule `ModelNames.Listed` applies on the server: `:latest`, and a
 * leading `registry.ollama.ai/` and `library/`, are implicit.
 */
const listedName = (name: string) =>
  name
    .toLowerCase()
    .replace(/:latest$/, '')
    .replace(/^registry\.ollama\.ai\//, '')
    .replace(/^library\//, '');

export const sameModelName = (a: string, b: string) => listedName(a) === listedName(b);
