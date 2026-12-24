import type { SearchHit } from './api';

/** The citation of a hit: the location the server gives, or the file and lines when it gives none. */
export function citationOf(hit: Pick<SearchHit, 'location' | 'filePath' | 'startLine' | 'endLine'>): string {
  if (hit.location) return hit.location;
  return hit.startLine != null && hit.endLine != null ? `${hit.filePath}:${hit.startLine}-${hit.endLine}` : hit.filePath;
}

/** A language name is put in a Markdown info string, so a name with anything but these characters is left out. */
const INFO_STRING = /^[\w+#.-]+$/;

/**
 * The shown hits as one Markdown block, to paste into a conversation: a heading with the citation and the section, then the
 * text in a fenced block. The fence is one backtick longer than the longest run in the text, so a hit that contains a fence
 * of its own does not end the block early.
 */
export function contextBlock(hits: SearchHit[]): string {
  return hits.map((h) => {
    const longest = Math.max(0, ...(h.content.match(/`+/g) ?? []).map((run) => run.length));
    const fence = '`'.repeat(Math.max(3, longest + 1));
    const info = h.language && INFO_STRING.test(h.language) ? h.language : '';
    const heading = `### ${citationOf(h)}${h.section ? ` (${h.section})` : ''}`;
    return `${heading}\n\n${fence}${info}\n${h.content}\n${fence}\n`;
  }).join('\n');
}
