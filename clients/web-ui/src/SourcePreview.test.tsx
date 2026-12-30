import { screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { ApiError, type SourcePreview } from './api';
import type { PreviewSourceRequest } from './generated';
import { SourcePreviewPanel } from './SourcePreview';
import { renderWithQuery as render } from './test/query';

const previewSource = vi.fn();

vi.mock('./api', async (importOriginal) => ({
  ...(await importOriginal<typeof import('./api')>()),
  api: { previewSource: (...a: unknown[]) => previewSource(...a) },
}));

const preview = (over: Partial<SourcePreview> = {}): SourcePreview => ({
  fileCount: 2,
  totalBytes: 2048,
  fileTypes: [{ name: '.md', files: 2 }],
  folders: [{ name: '', files: 1 }, { name: 'docs', files: 1 }],
  files: ['a.md', 'docs/b.md'],
  skippedCount: 0,
  skipped: [],
  ownedElsewhereCount: 0,
  warnings: [],
  changes: null,
  ...over,
});

const request: PreviewSourceRequest = { source: { workspacePath: 'lib', includeGlobs: ['*.md'] } };
const button = () => screen.getByRole('button', { name: 'Preview files' });

describe('the source preview', () => {
  beforeEach(() => {
    previewSource.mockReset();
  });

  it('asks with the settings on screen and lists what they would index', async () => {
    previewSource.mockResolvedValue(preview());
    render(<SourcePreviewPanel corpusId="c1" request={request} disabled={false} />);

    await userEvent.click(button());

    expect(await screen.findByText('2 files (2.0 KB) would be indexed.')).toBeInTheDocument();
    expect(previewSource).toHaveBeenCalledWith('c1', request);
    expect(screen.getByRole('status')).toHaveTextContent('File types: .md (2)');
    expect(screen.getByRole('status')).toHaveTextContent('Folders: not in a subfolder (1), docs (1)');
    expect(screen.getByText('docs/b.md')).toBeInTheDocument();
  });

  it('says what saving an edit would change, and which files it would remove', async () => {
    previewSource.mockResolvedValue(preview({
      skippedCount: 1,
      skipped: [{ path: 'big.md', reason: 'over the cap' }],
      changes: { addedCount: 0, added: [], removedCount: 120, removed: ['old.txt'] },
    }));
    render(<SourcePreviewPanel corpusId="c1" request={request} disabled={false} />);

    await userEvent.click(button());

    expect(await screen.findByText('Saving would add 0 files to the index and remove 120.')).toBeInTheDocument();
    expect(screen.getByText('Files that would be removed (120)')).toBeInTheDocument();
    expect(screen.getByText('old.txt')).toBeInTheDocument();
    expect(screen.getByText('The first 1 are listed.')).toBeInTheDocument();
    expect(screen.getByText('big.md: over the cap')).toBeInTheDocument();
    expect(screen.queryByText(/would be added \(/)).not.toBeInTheDocument();
  });

  it('drops the result once the settings differ from the ones it was asked with', async () => {
    previewSource.mockResolvedValue(preview());
    const view = render(<SourcePreviewPanel corpusId="c1" request={request} disabled={false} />);
    await userEvent.click(button());
    await screen.findByText('2 files (2.0 KB) would be indexed.');

    view.rerender(<SourcePreviewPanel corpusId="c1" disabled={false}
      request={{ source: { workspacePath: 'lib', includeGlobs: ['*.txt'] } }} />);

    expect(screen.queryByText('2 files (2.0 KB) would be indexed.')).not.toBeInTheDocument();
  });

  it('shows why the server refused', async () => {
    previewSource.mockRejectedValue(new ApiError(400, 'Folder not found'));
    render(<SourcePreviewPanel corpusId="c1" request={request} disabled={false} />);

    await userEvent.click(button());

    expect(await screen.findByText('Folder not found')).toBeInTheDocument();
  });

  it('cannot be asked while the form has nothing to ask with', () => {
    render(<SourcePreviewPanel corpusId="c1" request={request} disabled />);

    expect(button()).toBeDisabled();
  });
});
