# GitHub intake (schedule `github-intake`)

Load this file as the prompt of the automation `github-intake` of project dev-autopilot. The text below the line is the
prompt, unchanged. The same prompt is the template "GitHub intake" on the Automations page.

Turn it on (Automations, New schedule, template "GitHub intake", or paste the prompt):

1. Name `GitHub intake`, trigger On a schedule, repeats weekdays, at 08:00.
2. Model Sonnet 5.5, time limit 10 minutes (about $0.05 a run).
3. Save, switch it on, then press Run now. New open issues of the configured repository with the configured labels become
   tasks in the Inbox; a second run imports nothing twice.

The command is on the allowed list of scheduled runs (`autopilot intake github`, with `--project` fixed per run).

---

Run the command autopilot intake github --project dev-autopilot (no quotes, pipes or chaining). Then report each issue that became a task, one line each with the number and the title, or say in one line that nothing was new. If the command fails, start your answer with the word "blocked" and say what failed.
