import { post as apiPost } from './api.js';

/**
 * Task actions of the edit page for one project: create (the first save), close and reopen.
 * `post(path, body)` is injectable for tests; it defaults to the API client.
 */
export function taskActions(projectKey, { post = apiPost } = {}) {
  const tasks = `/projects/${encodeURIComponent(projectKey)}/tasks`;
  return {
    create: ({ title, text, labels } = {}) =>
      post(tasks, { title: String(title ?? '').trim(), body: text ?? '', labels: Array.isArray(labels) ? labels : [] }),
    close: number => post(`${tasks}/${encodeURIComponent(number)}/close`),
    reopen: number => post(`${tasks}/${encodeURIComponent(number)}/reopen`),
  };
}
