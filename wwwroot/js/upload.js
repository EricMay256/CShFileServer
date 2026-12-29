// Upload queue: one request per file (own progress, own error), at most `concurrency` in flight.
// No DOM here, so the scheduling rules are unit-tested in Node.

/**
 * @param {File[]} files
 * @param {(file: File, opts: {onProgress, signal}) => Promise<object>} send uploads one file
 * @param {{concurrency?: number, onChange?: (item) => void}} options onChange fires on every status/progress change
 * @returns {{items: object[], done: Promise<void>}} items: { file, status, progress, error, cancel() };
 *          status: 'queued' | 'uploading' | 'done' | 'failed' | 'cancelled'. `done` never rejects.
 */
export function uploadAll(files, send, { concurrency = 3, onChange = () => {} } = {}) {
  const items = files.map(file => {
    const controller = new AbortController();
    const item = { file, status: 'queued', progress: 0, error: null, cancel: () => controller.abort() };
    item.signal = controller.signal;
    controller.signal.addEventListener('abort', () => {
      if (item.status === 'queued') { item.status = 'cancelled'; onChange(item); }   // never starts
    }, { once: true });
    return item;
  });

  const queue = [...items];
  const worker = async () => {
    for (let item; (item = queue.shift()); ) {
      if (item.status !== 'queued') continue;     // cancelled while waiting
      item.status = 'uploading';
      onChange(item);
      try {
        item.entry = await send(item.file, {
          signal: item.signal,
          onProgress: p => { item.progress = p; onChange(item); },
        });
        item.status = 'done';
        item.progress = 1;
      } catch (e) {
        item.status = e?.name === 'AbortError' ? 'cancelled' : 'failed';
        item.error = item.status === 'failed' ? e : null;
      }
      onChange(item);
    }
  };

  const done = Promise.all(Array.from({ length: Math.min(concurrency, queue.length) }, worker)).then(() => {});
  return { items, done };
}
