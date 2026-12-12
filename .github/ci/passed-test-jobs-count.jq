# How many of the counted nightly test jobs (Windows and Ubuntu) passed.
[ .jobs[]
  | select(.name | test("^test [(](windows|ubuntu)-latest[)]$"))
  | select(.conclusion == "success") ]
| length
