# Add the five library reports

Labels: feature

The board wants five reports from the API. Each report is a read-only `GET` endpoint that
returns JSON with `200 OK`. Keep every report in its own file in a new folder
`src/Catalogue.Api/Reports/` (one endpoint class and one record type per report), and
register all five in `Program.cs`.

- `GET /reports/overdue`: active loans past their due date, with book title and member name.
- `GET /reports/popular-books`: the ten most borrowed books, with the number of loans.
- `GET /reports/member-activity`: for every member, the number of loans and of active loans.
- `GET /reports/author-summary`: for every author, the number of books and of copies.
- `GET /reports/availability`: for every book, the number of copies on the shelf now.

Every report needs its own tests. No existing endpoint changes its behaviour.
