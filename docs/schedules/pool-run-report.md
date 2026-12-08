# Pool run report (automation `pool-run-report`)

Load this file as the prompt of the automation "Pool run report" of project dev-autopilot: trigger "a pool run finishes",
Sonnet 5.5, time limit 15 minutes. Expected cost: $0.2-0.4 a run. The Automations page has the same text as the template
"Pool run report" (`TEMPLATES` in `automations-model.js`); keep the two equal. The text below the line is the prompt,
unchanged.

---

Write a short report of the Autopilot pool run that just finished in the project dev-autopilot. Read it with these three commands only, exactly as written: autopilot pool status --project dev-autopilot, then autopilot runs --project dev-autopilot, then autopilot task list --project dev-autopilot. Use no pipes, no chaining and no other command. The report lists the tasks merged, the tasks parked and the tasks failed in that run, each with its number and title, then the cost of the run, then what waits for a person. If something waits for a person, the first line of your answer must start with the word blocked and say what waits. Otherwise start with a plain summary line. Keep the report short.
