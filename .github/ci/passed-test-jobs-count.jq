# How many of the full test jobs (Windows, Ubuntu and macOS) passed.
[ .jobs[]
  | select(.name | test("^test [(](windows|ubuntu|macos)-latest[)]$"))
  | select(.conclusion == "success") ]
| length
