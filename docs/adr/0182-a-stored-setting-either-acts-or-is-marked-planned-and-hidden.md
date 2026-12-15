# 0182. A stored setting either acts or is marked planned and hidden

## Status

accepted

## Date

2026-12-15

## Context

Issue #613. `autopilot.json` has more than 250 keys in the records under `src/Autopilot.Core/Config`. Some are read and validated but
nothing acts on them: `trust` ("behaviour comes later"), `merge.by`, `pool.integration.finalPr`, `pool.onFailure.then`,
`targetBranchTemplate`, `targetBranchField`, `version`. A person can set such a key and see no effect, and the Settings page showed
`trust` as if it did something. Settings that are accepted but ignored have been a repeated kind of bug (#304, #447, #454). The settings
reference was written by hand and drifted from the records. Removing a key breaks the public `autopilot.json` contract (ADR 0150), so
this first round removes nothing.

## Decision

- A property of the settings records that nothing reads carries `[PlannedSetting("why")]` (`Autopilot.Core.Config`). Planned means stored
  and checked when the file is read, but no behaviour uses it yet.
- A convention test (`SettingsConventionTests`) reads the compiled code, not the text, and lists the callers of every setting's getter.
  The settings records, `ConfigLoader` (which only validates) and the pages that copy every field do not count as readers. A setting
  with no reader and no mark fails the build's tests; a marked setting that something reads fails them too, so the mark goes away in
  the change that gives the setting behaviour.
- The Settings page hides planned settings: `GET /projects/<key>/planned-settings` lists their paths, and the page leaves them out of
  its sections and its search.
- `docs/SETTINGS.md` is generated from the records (path, type, default, status and the first sentence of the summary comment). A test
  fails while the file differs from the records; `AUTOPILOT_UPDATE_DOCS=1` regenerates it.
- Nothing is removed in this round. A later round decides, setting by setting, which planned keys to remove or to give behaviour, and
  makes `doctor` name stored keys that are no longer used.

## Consequences

Good: adding a property that nothing reads fails the tests until it is marked, so an ignored setting is a visible choice. The page shows
no setting that does nothing, and the reference cannot drift.

Bad: the reader check sees a call to the getter, not that the value changes behaviour, so a setting read only to be logged passes. A key
read only through reflection or JSON paths counts as unread and needs the mark or a real reader. The reference's description is the first
sentence of the XML comment, so a poor comment gives a poor line.

## Alternatives considered

Remove the unused keys now: breaks existing files and needs a person to choose each one. Search the source text for the property name:
a name like `Enabled` is found everywhere, so it hides unread settings. A hand-kept list of planned keys: it drifts like the reference did.
