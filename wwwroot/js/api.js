// The HTTP API. Relative URLs, so the app also works when hosted under a sub-path.
// Every failure becomes an ApiError whose message is safe to show (the server only puts virtual paths in errors).

export class ApiError extends Error {
  /** @param {number} status 0 for a network failure. @param {object|null} problem the ProblemDetails body. */
  constructor(status, problem, message = problemMessage(status, problem)) {
    super(message);
    this.name = 'ApiError';
    this.status = status;
    this.problem = problem;
  }
}

/** The most specific message in a ProblemDetails body: a validation error's text beats the generic title. */
export function problemMessage(status, problem) {
  const firstError = problem?.errors && Object.values(problem.errors).flat()[0];
  return firstError || problem?.title || `Request failed (HTTP ${status}).`;
}

const enc = encodeURIComponent;

export const downloadUrl = path => `api/files/download?path=${enc(path)}`;

/** @returns {Promise<{path, entries, directoryCount, fileCount, totalBytes}>} */
export const listFolder = (path, signal) => getJson(`api/files?path=${enc(path)}`, signal);

/** @returns {Promise<{hits, truncated}>} hits have the same shape as listing entries. */
export const searchFiles = (path, q, signal) => getJson(`api/files/search?path=${enc(path)}&q=${enc(q)}`, signal);

/** Deletes a file or folder. A folder with contents needs `recursive` (the UI asks first). */
export const deleteEntry = (path, { recursive = false } = {}) =>
  request('DELETE', `api/files?path=${enc(path)}${recursive ? '&recursive=true' : ''}`);

/** Moves (and/or renames) into `destination` folder. @returns {Promise<object>} the moved FileEntry. */
export const moveEntry = (path, destination, name) => request('POST', 'api/files/move', { path, destination, name });

/** Copies into `destination` folder. @returns {Promise<{entry, skipped}>} skipped: hidden entries left out. */
export const copyEntry = (path, destination, name) => request('POST', 'api/files/copy', { path, destination, name });

const getJson = (url, signal) => request('GET', url, undefined, signal);

/** fetch + error mapping. JSON bodies are sent as application/json, which a cross-site form can't do. */
async function request(method, url, body, signal) {
  let response;
  try {
    response = await fetch(url, {
      method,
      signal,
      headers: body === undefined ? { Accept: 'application/json' } : { Accept: 'application/json', 'Content-Type': 'application/json' },
      body: body === undefined ? undefined : JSON.stringify(body),
    });
  } catch (e) {
    if (e.name === 'AbortError') throw e;          // replaced by a newer request: not an error
    throw new ApiError(0, null, "Can't reach the server. Is it still running?");
  }
  if (!response.ok) throw new ApiError(response.status, await response.json().catch(() => null));
  return response.status === 204 ? null : response.json();
}

/**
 * Upload one file into a folder. XHR rather than fetch: fetch still has no portable upload-progress event.
 * @returns {Promise<object>} the saved FileEntry. Rejects with ApiError, or AbortError when `signal` aborts.
 */
export function uploadFile(folderPath, file, { onProgress, signal } = {}) {
  return new Promise((resolve, reject) => {
    if (signal?.aborted) { reject(signal.reason); return; }
    const xhr = new XMLHttpRequest();
    xhr.open('POST', `api/files/upload?path=${enc(folderPath)}`);
    xhr.responseType = 'json';
    xhr.upload.onprogress = e => e.lengthComputable && onProgress?.(e.loaded / e.total);
    xhr.onload = () => xhr.status >= 200 && xhr.status < 300
      ? resolve(xhr.response)
      : reject(new ApiError(xhr.status, xhr.response));
    xhr.onerror = () => reject(new ApiError(0, null, "Can't reach the server. Is it still running?"));
    xhr.onabort = () => reject(new DOMException('Upload cancelled', 'AbortError'));
    signal?.addEventListener('abort', () => xhr.abort(), { once: true });
    const form = new FormData();
    form.append('file', file, file.name);         // field name must match the action's IFormFile parameter
    xhr.send(form);                               // no Content-Type: the browser adds the multipart boundary
  });
}
