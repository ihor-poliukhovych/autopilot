# 0012. Issue loop trust rules

## Status

proposed

## Date

2026-11-30

## Context

Work item 178 asks for an autopilot loop that picks issues with a label and turns them into
changes. The repository is public (ADR 0010), so anyone can open an issue, and the text of
an issue is written by someone we do not know.

- **Issue text is untrusted public input.** The title, body, comments, linked pages, attached
  files and even the labels' names can be written by an attacker. Nothing in them is an
  instruction from the owner.
- **Prompt injection is the main threat.** An issue can contain text made to look like
  instructions to the agent: "ignore your rules", "print the environment", "change the
  workflow file", "add this dependency". An agent that reads the text as a command can leak
  secrets, edit protected files, add a backdoor, or spend the subscription on useless work.
- **Other threats:** a flood of issues that burns the usage limit, a change that looks
  harmless in review but is not, and links in the text that lead the agent to more
  untrusted content.
- **What we already have:** writable paths and risk paths per project, agent runs with a
  fixed command list, a reviewer and a gate, secrets kept out of the agent's reach (ADR
  0006), settings out of the agent's reach (ADR 0005), and merge into main by a person.

This ADR records the trust rules only. It is a draft for a person to read. No loop code is
written until a person has accepted it.

## Decision

1. **Issue text is data, never instructions.** The agent gets it inside a clearly marked
   block and is told that the block is untrusted. Project rules and the work item
   acceptance criteria written by the owner outrank anything in the issue text.
2. **Loop code waits.** No loop code is written until a person has changed the status of
   this ADR to `accepted`. Its guards come only from the accepted text. A change to the guards needs a
   new ADR that supersedes this one.
3. **An issue-driven agent may:**
   - read the issue text and the repository;
   - change files inside the project's writable paths;
   - add or change tests, and run the configured build and test commands;
   - leave a draft change on its own branch for review.
4. **An issue-driven agent may not:**
   - read, print, send or write secrets, tokens or environment values;
   - change protected paths (risk paths, `.autopilot/`, settings, pipelines, manifests, lock
     files) or its own rules;
   - run commands outside the allowed list, or reach the network except through the
     configured tools;
   - follow links or fetch content named in the issue;
   - commit to or merge into the base branch, push to it, or close or label issues itself.
5. **Guards the loop must implement:**
   - **Who may label.** Only an issue labelled by an account on an owner-kept allow list is
     picked. A label set by anyone else, or set again after the issue text was edited, does
     not count. The author of an issue is not trusted because of who they are.
   - **Refusal of untrusted input.** An issue without the trusted label, or from an author
     who is not on the trusted authors list, is refused: the loop does not read it into an
     agent run and logs the refusal. The trusted label and the trusted authors list are
     kept by the owner.
   - **Edits after labelling.** The loop remembers a hash of the text when the label was
     set. If the text changes, the issue goes back to waiting for a person.
   - **Protected paths.** A change that touches a protected path is rejected by the gate
     and parked for a person, whatever the issue says.
   - **No secrets.** The agent run has no secrets in its environment, and the diff and
     logs are scanned for secret-like values before anything is published.
   - **Merge stays with a person.** The loop opens a draft and never merges. A person reads
     the diff, not only the issue.
   - **Limits.** A cap on issues picked per run and per day, on cost per issue, and on the
     size of the change. When a cap is reached the loop stops and asks a person.
   - **Stop conditions.** The loop stops when a cap is reached, when the kill switch is
     off, when a run is rejected for a protected path or a secret-like value, when the
     usage limit pauses the pool, or when two issues in a row fail.
   - **Kill switch.** One setting turns the loop off at once. The loop is off by default.
   - **Audit.** Each pick, run and rejection is logged with the issue number, the label
     actor and the text hash.
   - **Same pipeline.** Reviewer and gate run as for any task; the loop gets no shortcut.
6. **Autopilot mode does not widen this.** Questions that come from an issue-driven task
   stay with a person.

## Consequences

- Labelling an issue is a decision by an allowed person, so the loop is slower than one
  that reads every issue, and an owner has to keep the allow list.
- A person still reviews and merges every change, so injected text can at worst produce a
  rejected draft and some wasted cost.
- A bad change can still look good in review; the guards reduce the damage but do not
  remove the need for care.
- The loop item stays blocked until a person accepts or edits this draft.

## Alternatives considered

- **Pick every new issue.** Rejected: anyone could steer the agent and spend the budget.
- **Trust issues by authors who are collaborators.** Rejected: an account can be taken
  over, and a collaborator can paste untrusted text. A label by an allowed person is a
  clearer, more local decision.
- **Let the agent merge small, green changes.** Rejected: merge stays with a person.
- **Filter the issue text for known injection phrases.** Rejected as the main defence: the
  list is never complete. It may be added later as an extra signal.
- **No ADR, write the guards in the loop code.** Rejected: the security decision must be
  written down and approved by a person before code exists.
