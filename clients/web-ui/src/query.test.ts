import { signalWithTimeout } from './query';
import { describe, expect, it, vi } from 'vitest';

describe('a signal with a time limit', () => {
  it('aborts with the signal it was given, and for its reason', () => {
    const given = new AbortController();
    const signal = signalWithTimeout(given.signal, 60_000);
    expect(signal.aborted).toBe(false);

    given.abort(new Error('signed out'));

    expect(signal.reason).toEqual(new Error('signed out'));
  });

  it('is aborted from the start when the signal it was given already is', () => {
    expect(signalWithTimeout(AbortSignal.abort(), 60_000).aborted).toBe(true);
  });

  it('aborts when the time runs out', () => {
    const limit = new AbortController();
    const timeout = vi.spyOn(AbortSignal, 'timeout').mockReturnValue(limit.signal);
    const signal = signalWithTimeout(new AbortController().signal, 30_000);

    limit.abort();

    expect(timeout).toHaveBeenCalledWith(30_000);
    expect(signal.aborted).toBe(true);
    timeout.mockRestore();
  });
});
