import '@testing-library/jest-dom/vitest';
import { afterEach, vi } from 'vitest';
import { cleanup, configure } from '@testing-library/react';
import { notifyManager } from '@tanstack/react-query';

// findBy and waitFor give up after 1 s by default. On a loaded host a mocked answer and the renders after it can take
// longer, and a test then fails without a defect (reproduced with the answer delayed 1.2 s). A failure still shows in 5 s.
configure({ asyncUtilTimeout: 5000 });

// TanStack Query tells a screen about an answer on a later task. A test that releases an answer inside act() and then
// checks that something is not on screen would look before the screen was drawn, and pass whatever the code did.
notifyManager.setScheduler(queueMicrotask);

// Each test gets a clean document. Without this a modal from the previous test is still
// mounted and `getByLabelText` finds two of everything.
afterEach(cleanup);

/**
 * Gaps in jsdom, not in the app.
 *
 * The popover primitives measure and capture the pointer, and jsdom implements neither
 * the Pointer Events capture API nor ResizeObserver nor scrollIntoView. Without these a
 * select throws the moment it opens, which says nothing about whether the select works
 * in a browser. Everything here is a browser API jsdom simply does not have.
 */
Element.prototype.scrollIntoView ??= vi.fn();
Element.prototype.hasPointerCapture ??= vi.fn(() => false);
Element.prototype.setPointerCapture ??= vi.fn();
Element.prototype.releasePointerCapture ??= vi.fn();

globalThis.ResizeObserver ??= class {
  observe() {}
  unobserve() {}
  disconnect() {}
};

globalThis.DOMRect ??= class DOMRect {
  constructor(
    readonly x = 0,
    readonly y = 0,
    readonly width = 0,
    readonly height = 0,
  ) {}
  readonly top = 0;
  readonly left = 0;
  readonly right = 0;
  readonly bottom = 0;
  static fromRect() {
    return new DOMRect();
  }
  toJSON() {
    return {};
  }
} as unknown as typeof DOMRect;
