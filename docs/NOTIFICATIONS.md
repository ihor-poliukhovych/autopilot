# Notifications: the project webhook

A project can tell an outside tool when a task reaches a final state, so the tool does not have to poll.
It is off until `notifications.webhook.url` is set.

## Settings

In `autopilot.json`:

```json
{
  "notifications": {
    "webhook": {
      "url": "https://example.com/hook",
      "events": ["done", "done-needs-check", "failed", "needs-human"],
      "secretEnvVar": "CODEGATE_WEBHOOK_SECRET"
    }
  }
}
```

- `url`: a full http or https address. No url, no notification.
- `events`: the states that send one. Default: all four. A state that is not listed sends nothing.
- `secretEnvVar`: the **name** of an environment variable that holds the shared secret. The file never holds
  the secret itself; a secret value written there is not read.

The same three fields are in the project settings page, group **Notifications**. The page can also store
the secret in the workspace database (used when the variable is not set). The secret field is write-only:
the page and the API only say whether a secret is set and where it comes from, never its value.
Leave the field empty to keep the secret, or use "Remove stored secret".

`autopilot notify test` sends a sample payload to the configured url and prints the result.

## Payload

One `POST` with `Content-Type: application/json`:

```json
{
  "id": "602",
  "title": "feat(notify): a project webhook ...",
  "state": "done",
  "link": "https://...",
  "time": "2026-12-01T10:15:00+00:00"
}
```

| Field | Meaning |
|---|---|
| `id` | The task id. |
| `title` | The task title. |
| `state` | `done`, `done-needs-check`, `failed` or `needs-human`. |
| `link` | Link to the result; left out when there is none. |
| `time` | When the notification was made (ISO 8601). |

The per-AT statuses field is left out until the AT status feature exists.

## Signature

With a secret, the header `X-Autopilot-Signature` holds `sha256=` and the lower-case hex HMAC-SHA256 of the
exact request body bytes (UTF-8), keyed with the secret. The receiver computes the same over the raw body and
compares in constant time. Without a secret the header is not sent.

## Delivery

Each attempt times out after 5 seconds. A server error, a timeout, 408 or 429 is retried up to two more times,
after 1 s and then 2 s; other 4xx answers are not retried. A failed delivery is logged and shown on the task,
and never blocks or fails the pool. The secret is never written to logs, the UI, `task show` or the
`notify test` output.
