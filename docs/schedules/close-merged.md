# Close merged tasks (schedule `close-merged`)

Load this file as the prompt of the automation `close-merged` of project dev-autopilot. The text below the line is the
prompt, unchanged. The same prompt is the template "Close merged tasks" on the Automations page.

Turn it on (Automations, New schedule, template "Close merged tasks", or paste the prompt):

1. Name `Close merged tasks`, trigger On a schedule, repeats daily, at 07:30.
2. Model Sonnet 5.5, time limit 10 minutes (about $0.05 a run).
3. Save, switch it on, then press Run now. Tasks whose work is already in main are closed and listed in the run summary;
   a parked, queued or running task stays open.

The command is on the allowed list of scheduled runs (`autopilot task close-merged`, with `--project` fixed per run).

---

Run the command autopilot task close-merged --project dev-autopilot --yes (no quotes, pipes or dollar signs). Then report
the tasks it closed, one line each with the number and the title, or say in one line that nothing was closed. If the
command fails, start your answer with the word "blocked" and say what failed.
