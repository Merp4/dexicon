import type { SearchHit, TextLocation } from './api';

/** The name of the unit a document's page number counts, chosen from the file's extension as `SearchHit.UnitAnchor` does. */
function unitOf(filePath: string): string {
  const name = filePath.slice(Math.max(filePath.lastIndexOf('/'), filePath.lastIndexOf('\\')) + 1);
  const dot = name.lastIndexOf('.');
  const extension = dot < 0 ? '' : name.slice(dot).toLowerCase();
  if (extension === '.epub') return 'chapter';
  if (extension === '.ipynb') return 'cell';
  return extension === '.pptx' || extension === '.ppt' ? 'slide' : 'page';
}

/**
 * The citation of a hit: the location the server gives. A hit without one is cited by the server's rule for `Location`:
 * `file#unit=n` for a hit with a page number, otherwise `file:line`, or `file:start-end` when the lines differ.
 */
export function citationOf(hit: Pick<SearchHit, 'location' | 'filePath' | 'startLine' | 'endLine' | 'page'>): string {
  if (hit.location) return hit.location;
  if (hit.page != null) return `${hit.filePath}#${unitOf(hit.filePath)}=${hit.page}`;
  if (hit.startLine == null || hit.endLine == null) return hit.filePath;
  return hit.startLine === hit.endLine ? `${hit.filePath}:${hit.startLine}` : `${hit.filePath}:${hit.startLine}-${hit.endLine}`;
}

/** A language name is put in a Markdown info string, so a name with anything but these characters is left out. */
const INFO_STRING = /^[\w+#.-]+$/;

/** A copy's path or location, with its source folder ("/" for the workspace root) and corpus where they differ from the hit's. */
export function copyLabel(copy: Pick<TextLocation, 'sourceRoot' | 'corpusName'>, hit: SearchHit, path: string): string {
  const folder = copy.sourceRoot == null || copy.sourceRoot === hit.sourceRoot ? ''
    : copy.sourceRoot === '' ? '/' : `${copy.sourceRoot}/`;
  const corpus = copy.corpusName && copy.corpusName !== hit.corpusName ? `[${copy.corpusName}] ` : '';
  return `${corpus}${folder}${path}`;
}

/** The files a hit names as having its text, as a line under its heading. */
function sameTextLine(hit: SearchHit): string {
  if (!hit.sameTextAt?.length) return '';
  return `Same text also in: ${hit.sameTextAt.map((copy) => copyLabel(copy, hit, copy.location)).join(', ')}\n\n`;
}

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
    return `${heading}\n\n${sameTextLine(h)}${fence}${info}\n${h.content}\n${fence}\n`;
  }).join('\n');
}
