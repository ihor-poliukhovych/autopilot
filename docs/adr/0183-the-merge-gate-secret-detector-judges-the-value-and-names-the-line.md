# 0183. The merge gate secret detector judges the value and names the line

## Status

accepted

## Date

2026-12-15

## Context

Issue #628. The secret detector of the `security-detectors` gate check (ADR 0152) flagged any quoted literal of four or more characters
assigned to a name that contains `token`, `secret`, `password` and similar words. It rejected a change that held no secret: a constant
`TokenUrl = "https://login.example.com/oauth2/token"` in production code is high risk and stops the task. Its finding also named only the
file, so a person had to guess the line, and the first guess was wrong.

## Decision

- A finding of the detector names the line (the line number in the new file) and shows the value masked: the first two characters and
  four stars, or four stars alone for a short value, and its length. The gate message reads `<path>:<line>: ...`. To get the line,
  `SecurityDetectorGate.InputOf` keeps the line number of every added line (`ChangedFile.LineNumbers`).
- A literal assignment is judged by its value, never skipped only because of the name. The detector does not flag:
  - an `http(s)` URL, unless it holds credentials (`https://user:password@host`) or a secret-looking query parameter (`token=`, `key=`,
    `secret=`, `password=`, `sig=` with eight or more characters);
  - the value of `token_type` when it is a standard type (`Bearer`, `Basic`, `MAC`, `DPoP`, `Digest`);
  - a value that starts with `fake-`, only in a file that matches `gate.testPaths`.
- An assignment from a variable or a read of the configuration stays unflagged, as before. Private key headers and AWS access key ids
  are flagged as before.
- Where a possible secret is reported is unchanged: a finding outside `gate.testPaths` rejects the change as high risk, in a test file it
  is a warning.

## Consequences

Good: a client of an OAuth token endpoint is no longer rejected for its endpoint constant; a person sees at once which line fired.

Bad: a real credential that happens to be a URL without the shapes above, or a real secret that starts with `fake-` in a test file, is not
flagged. The change touches `SecurityDetectorGate.cs`, a risk path, so a person reviews the merge.

## Alternatives considered

- Only narrow the rule and show the masked value, without the line number: the message without a line is what misled the reader.
- Skip names that end in `Url` or `Endpoint`: a rule that looks at the name hides a real secret that has such a name; the value decides.
- Keep the rule as it is: it rejects correct code.
