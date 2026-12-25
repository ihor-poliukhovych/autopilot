# Names of the full test jobs (Windows, Ubuntu and macOS) that ended red.
# No backslash in the pattern: in a jq string "\(" starts an interpolation, which broke the report job once.
.jobs[]
| select(.name | test("^test [(](windows|ubuntu|macos)-latest[)]$"))
| select(.conclusion == "failure" or .conclusion == "timed_out")
| .name
