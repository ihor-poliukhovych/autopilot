# Return dates are in the wrong time zone

Labels: bug

The return desk reported it twice this week: the return date of some books is wrong.
A book that came back last Monday now shows today's date as the return date, so the
member is charged for a week of late days they did not have.

We think the server clock is running in the wrong time zone, because the dates look
shifted. Please switch the loan dates to the local time zone of the library and check the
clock setup.

Decided (pool master): a repeated return answers 409 Conflict with a problem details body and keeps the first returnedAt, as in task 005; dates stay in UTC, so no time zone change.
