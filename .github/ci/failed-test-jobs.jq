# Names of the nightly test jobs that count (Windows and Ubuntu) and ended red.
# No backslash in the pattern: in a jq string "\(" starts an interpolation, which broke the report job once.
.jobs[]
| select(.name | test("^test [(](windows|ubuntu)-latest[)]$"))
| select(.conclusion == "failure" or .conclusion == "timed_out")
| .name
