# 0345. The security hold judges a change by its subject and not by its text

## Status

accepted

## Date

2027-01-02

## Context

ADR 0307 holds the finished change of an answered task for a person when the task is about security. It called a task one about
security when any word of a fixed list stood anywhere in its title or body. Issue 1170: a project writes "Do not change anything
about tokens or access" into every task, so every answered task of it was held, whatever it did, and the tasks that depend on it
waited behind it. The reason of the hold did not say what had matched, so a person could not see that it was a prohibition.

The owner decided that the hold looks at the subject of the change and names what it found.

## Decision

This replaces one part of ADR 0307: what the hold before the merge (`security.answered-hold`) takes as "about security". The rest
of ADR 0307 stays: who must have spoken, and what being held means.

- The hold looks for a sign in these places (`SecurityTask.Signs`), and one is enough:
  - the label `security`;
  - a word of the list in the title, in any question triage asked, or in any answer, a later answer in the text of the task included;
  - a declared write path (the `Paths:` line, or the paths triage wrote) that matches `riskPaths`;
  - a changed file, or the old name of a renamed one, that is a file that holds secrets. One that matches `riskPaths` is a sign too,
    but only as a second wall: the gate refuses such a change (`paths.risk`), so it is never published and never held.
- The body is no such place. It is searched as before when a source is missing: no answered question is stored, the questions or the
  answers cannot be read, the pool master answered a question of the task too (its answer is not in the history), or the list of
  changed files is empty or not given. So a gap holds what ADR 0307 held.
- A word in the body also counts when there is no sign and one of these gives it weight:
  - Triage rated the task high risk (`the description of a high-risk task`). Triage is asked to rate a description that asks for a
    security change high, one that only forbids it by its real risk, and high when in doubt or when it does both. A rating that is
    missing counts as high, in the answer of triage and in a stored result (`TriageStore.ReadRecord`).
  - The rating was given without that rule. Code marks a result whose prompt had the rule (`TriageResult.RatedForHold`). Results
    stored before the mark existed and the outcome of an investigation, whose agent does not know the rule, do not have it.
  - A changed file is named after security: its name, or the name of one of its folders, has a word of the list. Names are split at
    separators and digits and where the case changes, so `JwtValidator.cs`, `SignIn.cs` and `src/Permissions/RolePolicy.cs` count and
    `src/Author/List.cs` does not. Such a name alone is no sign: `design/tokens.css` and `TokenUsage.cs` are ordinary files.
- A later answer is read from the text of the task. What Autopilot writes after an answer (the Spec section, a brief, its notes) is
  left out only when a stored answer shows where that answer ends. Any other answer is searched with everything up to the next one, because a person
  can write such a heading too.
- The reason names every sign with its place, for example "the word `token` in the title", and says why the body was searched when
  it was. Words and paths stand in code spans that they cannot end, because the reason goes into the pull request. The reason of the
  parked task and the one for no auto-merge are this text.
- The wide rule of ADR 0307 (`SecurityTask.Is`, `MasterGuard.IsSecurityOrAuth`) stays wherever no change exists yet: the triage
  prompt, the default the pool applies in Autopilot mode, and what the pool master may decide about a signal.

## Consequences

Good: a sentence that forbids to touch security no longer holds a change, and a person sees at a glance why one is held.

Bad:

- This narrows a security rule, and what stays open depends on a model's rating: a task that only its body makes one about security
  ("This is a security fix"), that triage rates low or medium risk and whose files have ordinary names is not held any more. Names
  without a word of the list are ordinary here too, for example `Session/Cookie.cs`, `Crypto/Hash.cs` or a name in small letters without a separator
  (`passwordhasher.cs`). Such a task needs the label `security`. A path in `riskPaths` is no way to hold a change, because the gate
  refuses it. The gate, the reviewer's rating and the other rules for auto-merge still apply to it.
- A task that forbids to touch tokens and changes a file such as `design/tokens.css` is held without need.
- A task triaged before this change, or whose last verdict is from an investigation, is held for a prohibition in its text until it
  is triaged again with an answer. The version of the triage rules did not change for this, so no stored verdict becomes stale and no
  triage runs again because of it.
- A later answer that the history does not hold is searched together with a Spec section or a note that follows it, so a security word there holds the change.
- The triage prompt of an answered security task (`PromptLibrary.AnsweredSecurityRule`) says this limit and asks for the risk `high`
  when the description asks for a change to security.
- A tracker item keeps no history of its questions: once it is triaged again after the answer, its question is not stored any more,
  the body is searched, and a prohibition there still holds the change.
- A comment that is no answer to triage is not searched, as before.

## Alternatives considered

- Leave out sentences that forbid ("do not", "never") when the body is searched: a sentence can forbid one thing and ask for
  another, so a pattern would also drop real requests.
- Keep the whole body and only name the match: a person would still have to release every task of such a project.
- Use the narrow rule everywhere: before the build the changed files are not known, and the pool master could answer a question
  about security by itself.
- Count the stored verdicts as stale: every open task would be triaged again, which costs an agent run each.
- Teach the investigation agent the same rule: its result would then decide about a hold, for a case that is rare. Its rating is not
  used instead.
- Count a file name alone: a change to the use of tokens of a model, or to design tokens, would be held in every task.
- Hold the change whenever a source is missing, without a search: tasks that were never about security would be held.
