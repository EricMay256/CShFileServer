/**
 * Wrap async fn(...args, signal) so that only the LATEST call wins:
 *  - each call passes a fresh AbortSignal as the last argument and aborts the previous call's signal;
 *  - a superseded (or cancelled) call rejects with a DOMException named 'AbortError', EVEN IF fn ignored the
 *    signal and resolved anyway: a slow old response can never overwrite a newer one;
 *  - the latest call resolves/rejects with fn's own result/error.
 * Callers ignore AbortError: it means "replaced", not "failed". `.cancel()` aborts the current call, if any.
 */
export function latestOnly(fn) {
  let current = null;                             // shared by every call: the controller of the newest call
  const abortError = message => new DOMException(message, 'AbortError');
  const run = async (...args) => {
    current?.abort(abortError('Superseded by a newer call'));
    const controller = new AbortController();
    current = controller;
    let result;
    try {
      result = await fn(...args, controller.signal);
    } catch (e) {
      if (!controller.signal.aborted) throw e;            // the latest call's own failure
    } finally {
      if (current === controller) current = null;         // a stale call must not clear a newer call's controller
    }
    if (controller.signal.aborted) throw controller.signal.reason;  // stale: superseded or cancelled, even if fn ignored the signal
    return result;
  };
  run.cancel = () => current?.abort(abortError('Cancelled'));
  return run;
}

/** Calls fn with the last arguments once `ms` passed without another call. `.flush()` runs it now; `.cancel()` drops it. */
export function debounce(fn, ms) {
  let timer, pending;
  const flush = () => {
    clearTimeout(timer);
    if (!pending) return;
    const args = pending;
    pending = undefined;
    fn(...args);
  };
  const run = (...args) => {
    pending = args;
    clearTimeout(timer);
    timer = setTimeout(flush, ms);
  };
  run.flush = flush;
  run.cancel = () => { clearTimeout(timer); pending = undefined; };
  return run;
}
