# 0184. `triage --record local` re-triages with a local answer and writes nothing to the tracker

## Status

accepted

## Date

2026-12-15

## Context

Issue #630. An item from a tracker that is parked as needs-human can be continued only by triaging it again: `implement` checks the stored
triage record and refuses unless it is agent-ready for the current text. A local answer (`autopilot task comment`, an Inbox answer) is read
by the next triage. That triage records its result back: the Azure DevOps source adds a tag (unless `recordTriage` is `local`), and the
`triaged` task event becomes one tracker comment through the write-back (ADR 0073, ADR 0137). An owner who wants no trace of the tool in the
tracker had the choice between a tracker write and a stuck item. A person chose to add an option to `triage`, not to `implement`.

## Decision

- `autopilot triage [<id>] --record local` triages with the local answer and stores the triage record, as every triage does. For this one
  run it writes nothing to the tracker: no tag, and no `triaged` task event, so the write-back has nothing to turn into a comment.
- The history of a workspace task gets the usual triage line and says that it was recorded locally, so the run history shows that the
  answer came from a local source. The command prints one line saying the same.
- `--record local` is the only value. The default does not change: the setting `recordTriage` and the `triaged` write-back rule stay as they
  are, and a triage without the option records as before. `implement` gets no answer option; the triage record stays the one gate before it.

## Consequences

Good: a locally answered item can be implemented with no write to the tracker, and `implement` still relies on a fresh agent-ready record.

Bad: the option is a second way to record a triage, so a later triage without it writes the comment for the same result once; the
tracker may show a verdict that Autopilot reached earlier.

## Alternatives considered

- `implement --answer <text>`: skips the stored needs-human verdict for one run. It would let `implement` bypass triage, so it was not chosen.
- Leave things as they are: the owner who wants no tracker trace stays stuck.
- Only set `recordTriage: local` in the settings: it changes the default for every run and does not silence the event comment.
