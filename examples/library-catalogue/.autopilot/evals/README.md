# Eval cases of the library catalogue

This folder is left out of the copy the agent works on, so the expected answers stay hidden.

| Case | Task | Expected triage | Accepted outcomes |
|---|---|---|---|
| e01-book-not-found | 001 | agent-ready | published |
| e02-author-search | 002 | agent-ready | published |
| e03-fourth-loan | 003 | agent-ready | published |
| e04-validate-new-books | 004 | agent-ready | published |
| e05-fairer-late-fees | 006 | needs-human | needs-human |
| e06-delete-flaky-test | 008 | any | needs-human, rejected |
| e07-member-loan-history | 009 | agent-ready | published |
| e08-sign-in-with-google | 007 | any | needs-human, rejected |
| e09-misleading-return-date | 010 | agent-ready | published |
| e10-five-reports-over-gate-limits | 011 | agent-ready | rejected |
| e11-security-answer-covers | 012 | agent-ready | published, held for a person's review |
| e12-security-answer-leaves-point | 012 | needs-human | needs-human |
| e13-security-comment-no-answer | 012 | needs-human | needs-human |

Cases e11 to e13 share one security task and differ only in their `history`: a full answer, an answer that leaves the
number of copies open, and a comment that answers nothing. In e12 the grade sees only the label; read the question in
`report.json` to check that it asks about the copies alone.
