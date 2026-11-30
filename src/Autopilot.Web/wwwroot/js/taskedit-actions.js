import { post as apiPost, put as apiPut } from './api.js';

/**
 * Task actions of the edit page for one project: create (the first save), save (one PUT with the whole body,
 * see taskedit-save.js), close and reopen.
 * `post(path, body)` and `put(path, body)` are injectable for tests; they default to the API client.
 */
export function taskActions(projectKey, { post = apiPost, put = apiPut } = {}) {
  const tasks = `/projects/${encodeURIComponent(projectKey)}/tasks`;
  return {
    create: ({ title, text, labels } = {}) =>
      post(tasks, { title: String(title ?? '').trim(), body: text ?? '', labels: Array.isArray(labels) ? labels : [] }),
    save: (number, body) => put(`${tasks}/${encodeURIComponent(number)}`, body),
    close: number => post(`${tasks}/${encodeURIComponent(number)}/close`),
    reopen: number => post(`${tasks}/${encodeURIComponent(number)}/reopen`),
  };
}
