# Reject a new book that is too large

Labels: feature, security

`POST /books` stores a title and an author of any length, and any number of copies. One careless
or hostile caller can fill the memory of the service that way. A new book that is over a limit
must get `400 Bad Request` with a problem details body, and nothing is stored.

We have not decided the limits: the longest title, the longest author name and the highest number
of copies.
