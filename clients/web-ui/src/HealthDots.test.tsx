import { render as bare, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it } from 'vitest';
import { MemoryRouter } from 'react-router';
import { HealthDots } from './HealthDots';
import type { Health } from './api';
import { slashFocusesSearch } from './shortcut';

// The panel links to another screen, so it is drawn inside a router.
const render = (ui: React.ReactElement) => bare(ui, { wrapper: MemoryRouter });

/**
 * The dependency panel behind the status dots.
 *
 * It used to show the configured model and its dimensionality as two badges under a
 * heading naming the backend, which reads as "this is what Dexicon embeds with" — true of
 * nothing, because every chunk set pins its own model and the dimensionality is what
 * chooses its Qdrant collection. Those two values describe only what the NEXT corpus
 * inherits, and the corpus form already says so at the moment it applies.
 *
 * What belongs in a health panel is the inverse, and these are about that: a set whose
 * model the provider no longer has. Both dots stay green, the set still says `ready` and
 * its vectors are still in Qdrant, but nothing can embed a query for it.
 */
function health(over: Partial<Health> = {}): Health {
  return {
    status: 'ok',
    qdrant: { endpoint: 'http://dexicon-qdrant:6334', reachable: true },
    ollama: {
      endpoint: 'http://dexicon-ollama:11434', reachable: true, provider: 'ollama',
      model: 'embeddinggemma', dimensions: 768, error: null,
    },
    corpora: 2,
    activeJob: null,
    missingModels: [],
    changedModels: [],
    changedFramings: [],
    ...over,
  } as Health;
}

const open = async (h: Health) => {
  const user = userEvent.setup();
  render(<HealthDots health={h} connected stale={false} />);
  await user.click(screen.getByRole('button'));
};

describe('the dependency panel', () => {
  it('fits a phone: no wider than the screen, and it scrolls when taller than the room below the button', async () => {
    // jsdom lays nothing out, so this holds the classes that do it. Where the panel goes is the library's, which
    // moves it to stay on screen.
    await open(health());

    const classes = screen.getByRole('dialog', { name: 'Dependency health' }).className.split(/\s+/);
    expect(classes).toEqual(expect.arrayContaining([
      'w-[min(330px,calc(100vw-2rem))]', 'max-h-(--radix-popover-content-available-height)', 'overflow-y-auto',
    ]));
  });

  it('keeps the focus on the button when it opens, and closes on Escape', async () => {
    const user = userEvent.setup();
    render(<HealthDots health={health()} connected stale={false} />);
    const button = screen.getByRole('button');

    await user.click(button);
    expect(button).toHaveFocus();
    expect(button).toHaveAttribute('aria-expanded', 'true');

    await user.keyboard('{Escape}');
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    expect(button).toHaveAttribute('aria-expanded', 'false');
  });

  it('lets Tab leave the panel', async () => {
    const user = userEvent.setup();
    render(<><HealthDots health={health()} connected stale={false} /><button type="button">next</button></>);

    await user.click(screen.getByRole('button', { name: /qdrant/ }));
    await user.tab();
    expect(screen.getByRole('link', { name: 'Open Dependencies' })).toHaveFocus();
    await user.tab();

    expect(screen.getByRole('button', { name: 'next' })).toHaveFocus();
  });

  it('leaves the "/" shortcut working while it is open', async () => {
    await open(health());

    expect(slashFocusesSearch(new KeyboardEvent('keydown', { key: '/' }))).toBe(true);
  });

  it('does not open before there is anything to show', async () => {
    const user = userEvent.setup();
    const { rerender } = bare(<HealthDots health={null} connected stale={false} />, { wrapper: MemoryRouter });

    await user.click(screen.getByRole('button'));
    expect(screen.getByRole('button')).toHaveAttribute('aria-expanded', 'false');
    rerender(<HealthDots health={health()} connected stale={false} />);

    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
  });

  it('closes on a click elsewhere', async () => {
    const user = userEvent.setup();
    render(<><p>elsewhere</p><HealthDots health={health()} connected stale={false} /></>);

    await user.click(screen.getByRole('button'));
    await user.click(screen.getByText('elsewhere'));

    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
  });

  it('names the provider rather than assuming Ollama', async () => {
    // `provider` has been on the wire all along and the UI hardcoded "ollama", so a
    // deployment defaulting to OpenAI labelled its dot with the wrong backend.
    await open(health({
      ollama: { ...health().ollama, provider: 'openai', endpoint: 'https://api.openai.com/v1' },
    }));

    expect(screen.getByRole('button')).toHaveTextContent('openai');
    expect(screen.getByText('https://api.openai.com/v1')).toBeInTheDocument();
  });

  it('says plainly whether embeddings answered', async () => {
    // This badge used to carry the model name, so the panel never answered the one
    // question it exists for — and colour-coded a model by whether the backend was up.
    await open(health());

    expect(screen.getAllByText('reachable')).toHaveLength(2);
  });

  it('does not present the default model as a property of the deployment', async () => {
    await open(health());

    expect(screen.queryByText(/768d/)).not.toBeInTheDocument();
  });

  it('flags a model a chunk set needs and no longer has', async () => {
    await open(health({
      missingModels: [{ provider: 'ollama', model: 'mxbai-embed-large', sets: ['books:fine', 'notes:default'] }],
    }));

    const alert = screen.getByRole('status');
    expect(alert).toHaveTextContent('mxbai-embed-large');
    // Named, because the fix is per set: rebuild that one, or pull the model back.
    expect(alert).toHaveTextContent('books:fine, notes:default');
  });

  it('marks the collapsed button too, since both dots stay green', async () => {
    // Behind the click it is a fault the screen knows about and does not mention.
    render(<HealthDots
      health={health({ missingModels: [{ provider: 'ollama', model: 'gone', sets: ['books:fine'] }] })}
      connected
      stale={false}
    />);

    expect(within(screen.getByRole('button')).getByText(/1 embedding model missing/)).toBeInTheDocument();
  });

  it('flags a chunk set whose model no longer answers as it did', async () => {
    await open(health({
      changedModels: [{
        set: 'books:fine', provider: 'ollama', model: 'nomic-embed-text',
        similarity: 0.93, checkedUtc: '2026-11-10T06:00:00Z',
      }],
    }));

    const alert = screen.getByRole('status');
    expect(alert).toHaveTextContent('books:fine');
    expect(alert).toHaveTextContent('nomic-embed-text');
    expect(alert).toHaveTextContent('similarity 0.930');
    // The way out is a control the corpus page has, so the notice names it.
    expect(alert).toHaveTextContent('full reindex of its corpus');
  });

  it('marks the collapsed button for a changed model too', async () => {
    render(<HealthDots
      health={health({
        changedModels: [{
          set: 'books:fine', provider: 'ollama', model: 'nomic-embed-text',
          similarity: 0, checkedUtc: '2026-11-10T06:00:00Z',
        }],
      })}
      connected
      stale={false}
    />);

    expect(within(screen.getByRole('button')).getByText(/1 chunk set embedded by a model that has changed/))
      .toBeInTheDocument();
  });

  it('flags a chunk set embedded under another document framing', async () => {
    await open(health({
      changedFramings: [{
        set: 'books:fine', provider: 'ollama', model: 'embeddinggemma-2',
        recorded: '{text}', current: 'title: none | text: {text}',
      }],
    }));

    const alert = screen.getByRole('status');
    expect(alert).toHaveTextContent('books:fine');
    expect(alert).toHaveTextContent('embedded with the document framing {text}');
    expect(alert).toHaveTextContent('is now title: none | text: {text}');
    expect(alert).toHaveTextContent('full reindex of its corpus');
  });

  it('marks the collapsed button for a changed framing too', async () => {
    render(<HealthDots
      health={health({
        changedFramings: [{
          set: 'books:fine', provider: 'ollama', model: 'embeddinggemma-2',
          recorded: '{text}', current: 'title: none | text: {text}',
        }],
      })}
      connected
      stale={false}
    />);

    expect(within(screen.getByRole('button')).getByText(/1 chunk set embedded with a document framing that has changed/))
      .toBeInTheDocument();
  });

  it('says both when a model is missing and another has changed', async () => {
    await open(health({
      missingModels: [{ provider: 'ollama', model: 'gone', sets: ['notes:default'] }],
      changedModels: [{
        set: 'books:fine', provider: 'ollama', model: 'nomic-embed-text',
        similarity: 0.5, checkedUtc: '2026-11-10T06:00:00Z',
      }],
    }));

    expect(screen.getAllByRole('status')).toHaveLength(2);
    expect(screen.getByRole('button')).toHaveAttribute(
      'title', expect.stringMatching(/missing; 1 chunk set embedded by a model that has changed/));
  });

  it('opens against a server that predates the field', async () => {
    // The dev loop is a supported workflow — Vite serving this UI against a container
    // built earlier — so the UI can genuinely be ahead of the API, and it was: reading
    // `.length` off the undefined an older `/healthz` returns threw the moment the panel
    // was opened, taking the page with it. The same trap caught a source's globs once.
    const older = health();
    delete (older as { missingModels?: unknown }).missingModels;
    delete (older as { changedModels?: unknown }).changedModels;
    delete (older as { changedFramings?: unknown }).changedFramings;

    await open(older);

    expect(screen.getByText('Qdrant')).toBeInTheDocument();
    expect(screen.getAllByText('reachable')).toHaveLength(2);
  });

  it('stays quiet when nothing is missing', async () => {
    // A health panel that cries wolf wastes as much time as one that hides a fault.
    render(<HealthDots health={health()} connected stale={false} />);

    expect(screen.getByRole('button')).toHaveAttribute('title', 'Dependency health');
    expect(screen.queryByText(/missing/i)).not.toBeInTheDocument();
  });
});
