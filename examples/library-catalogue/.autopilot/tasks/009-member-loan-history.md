# Show a member's loans

Labels: feature

At the front desk we cannot see what a member has borrowed. Add two read-only endpoints.

Rules:

- `GET /loans/{id}` returns the loan as JSON (`200 OK`), or `404 Not Found` with a problem
  details body when there is no such loan.
- `GET /members/{id}/loans` returns every loan of that member as a JSON array, ordered by
  loan id. An unknown member answers `404 Not Found` with a problem details body. A member
  without loans gets `200 OK` and an empty array.
- `GET /members/{id}/loans?active=true` returns only the loans that are not returned yet.
  Any other value, or no value, returns all loans.
- No existing endpoint changes its behaviour.
