# Stale task triage (automation `stale-task-triage`)

Automation `stale-task-triage` ("Stale task triage") of project dev-autopilot: every Monday at 09:00, model Sonnet 5.5,
time limit 20 minutes. Expected cost: $0.3-0.6 a week. It replaces the old template "Stale task reminder". The
Automations page has the same text as the template "Stale task triage" (`stale-tasks` in `TEMPLATES` in
`automations-model.js`); keep the two equal. The text below the line is the prompt, unchanged.

The run only reads. It uses `task list`, `task show` and `pool status` of its own project (ADR 0055) and changes no task.

Turn it on:

1. Automations, New schedule, template "Stale task triage" (or paste the prompt). Name `Stale task triage`, trigger On a
   schedule, repeats Monday, at 09:00, model Sonnet 5.5, time limit 20 minutes.
2. Save, then `autopilot schedule on stale-task-triage --project dev-autopilot`.
3. Check it with Run now: the answer lists only open tasks not updated for 14 days and not in the pool, each with a
   suggestion (keep, close or split) and a reason. The task history shows no change made by the run.

---

List the open tasks of the project dev-autopilot that were not updated for 14 days and are not in the pool. Read them with these commands only, exactly as written: autopilot task list --project dev-autopilot, then autopilot task show <number> --project dev-autopilot for each task you need to look at (replace <number> with the task number), and autopilot pool status --project dev-autopilot to see which tasks are in the pool. Use no pipes, no chaining and no other command. You may not change any task: this run only reads. Skip every task that was updated in the last 14 days, every task in the pool, and every task that is not open. For each task that is left, write one line with its number, its title, the date of its last change, and one suggestion: keep, close or split, followed by one line saying why. If no task is left, say so in one line.
