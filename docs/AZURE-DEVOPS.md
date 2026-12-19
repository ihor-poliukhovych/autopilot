# Azure DevOps

Autopilot can read work items from Azure Boards and publish a passed change as a
**draft pull request** in Azure Repos. The agent never merges: a branch policy on the
target branch needs a person's approval, and the agent's own identity has no right to
get around it. This page sets that up step by step.

The examples use a made-up organisation `https://dev.azure.com/contoso`, project
`Shop` and repository `shop-api`. Use your own names.

## 1. Create a separate identity for the agent

Do not use your own account. The agent should act under an identity that has only the
rights it needs, so that Azure DevOps itself stops it from merging.

Pick one:

- **A service account user**: a separate Microsoft Entra (or Microsoft) account, for
  example `autopilot-agent@contoso.example`. Add it to the organisation in
  *Organization settings > Users > Add users* with the **Basic** access level, and add
  it to project `Shop` in the **Contributors** group.
- **A service principal**: an app registration in Microsoft Entra ID. Add it in
  *Organization settings > Users > Add users* (search for the app's name), access level
  **Basic**, project `Shop`, group **Contributors**. A service principal cannot have a
  personal access token; sign in with the Azure CLI instead (step 4, option B; also for
  a certificate) or use a client secret (option C).

The agent identity also **reads the work items**: when the work item source and the publisher are both Azure DevOps,
they use one settings block (the publisher's wins), so one sign-in does both. Giving only the publisher its own
`azureConfigDir` therefore changes who reads the items too. A query with `@Me` then means the agent, which has
nothing assigned, and the list is empty without an error. Write the person's account out in the query
(`[System.AssignedTo] = 'person@contoso.example'`) or select the items with a tag (the default). `autopilot doctor`
warns when the query uses `@Me` and the signed-in account is not a person.

Do not add the identity to *Project Administrators*, *Project Collection
Administrators* or any group that can change policies or permissions.

## 2. Set the repository permissions

Open *Project settings > Repositories > shop-api > Security*, select the agent
identity (add it with *Add* if it is not listed) and set:

| Permission | Set to |
|---|---|
| Read | Allow |
| Contribute | Allow |
| Create branch | Allow |
| Contribute to pull requests | Allow |
| Force push (rewrite history and delete branches) | **Deny** |
| Bypass policies when pushing | **Deny** |
| Bypass policies when completing pull requests | **Deny** |
| Edit policies | **Deny** |
| Manage permissions | **Deny** |
| Create tag, Manage notes, Create / Delete / Rename repository, Remove others' locks | Not set or Deny |

An explicit Deny wins over an Allow the identity gets from a group, so set the five
**Deny** rows on the identity itself.

For work items, *Contributors* can already read, edit and comment on work items in
the project's area paths. Nothing else is needed.

## 3. Protect the target branch

Open *Project settings > Repositories > shop-api > Policies*, choose the target
branch (the `baseBranch` in `autopilot.json`, for example `main`) and turn on
**Require a minimum number of reviewers**:

- Minimum number of reviewers: **1** or more.
- **Allow requestors to approve their own changes**: off.
- Keep the policy **required** (not optional).

This is what makes a person approve every merge. `autopilot doctor` checks it.

## 4. Give the agent a token

The token is read only from a user environment variable whose name starts with
`AUTOPILOT_` (default `AUTOPILOT_ADO_PAT`), or from the Azure CLI. It is never written
to a file, a URL, a git config file or a log.

### Option A: personal access token (service account user)

1. Sign in to `https://dev.azure.com/contoso` **as the agent identity**.
2. Open *User settings > Personal access tokens > New Token*.
3. Organisation: `contoso` only. Expiration: as short as you can manage (for example
   30 days).
4. Scopes: *Custom defined*, then only:
   - **Work Items: Read & write**
   - **Code: Read & write**
   - **Project and Team: Read** (used by the project check in `autopilot doctor`)
5. Copy the token and store it as a **user** environment variable. In PowerShell:

   ```powershell
   [Environment]::SetEnvironmentVariable('AUTOPILOT_ADO_PAT', '<paste the token>', 'User')
   ```

   On Linux or macOS, add `export AUTOPILOT_ADO_PAT=...` to your shell profile, readable
   only by you.
6. Open a new terminal so the variable is visible.

Several projects can use different tokens: set `"tokenVariable": "AUTOPILOT_SHOP_PAT"`
in the settings and store the token under that name.

### Option B: Azure CLI (service principal or a user)

Install the Azure CLI, sign in as the agent identity (`az login`, or
`az login --service-principal ...` for a service principal, see below) and set `"auth": "az"`.
Autopilot then runs
`az account get-access-token --resource 499b84ac-1321-427f-aa17-267ca6975798 --query accessToken -o tsv`
for each command and sends the result as a Bearer token.

#### Service principal with a certificate

Use this when the service principal has a certificate instead of a client secret.
The login stays in the project's own Azure CLI folder (`azureConfigDir`, ADR 0141), so it
does not touch your own `az` sign-in.

1. Put the certificate and its private key in one PEM file outside the project folder, for
   example `~/.autopilot-az/shop/agent.pem`, readable only by you. Upload the public part
   of the certificate to the app registration in Microsoft Entra ID (*Certificates &
   secrets > Certificates*).
2. In `autopilot.json`, set `"auth": "az"` and `azureConfigDir` in the settings block of
   the work item source and of the publisher:

   ```json
   "settings": {
     "organizationUrl": "https://dev.azure.com/contoso",
     "project": "Shop",
     "repository": "shop-api",
     "auth": "az",
     "azureConfigDir": "~/.autopilot-az/shop"
   }
   ```

3. Sign in once, with `AZURE_CONFIG_DIR` set to that folder. In PowerShell:

   ```powershell
   $env:AZURE_CONFIG_DIR = "$HOME/.autopilot-az/shop"
   az login --service-principal --username <application-client-id> --tenant <tenant-id> --password "$HOME/.autopilot-az/shop/agent.pem" --allow-no-subscriptions
   ```

   For a service principal the Azure CLI takes the path of the PEM file where it would
   take a client secret: the `--password` value is a path to a file here, not the key
   itself. `--allow-no-subscriptions` is for a principal that has no Azure subscription,
   which is the usual case when it is used for Azure DevOps only.
4. Check the login, still with `AZURE_CONFIG_DIR` set:

   ```powershell
   az account show
   ```

   `user.type` is `servicePrincipal` and `user.name` is the application id. Then run
   `autopilot ado check --project shop`: its sign-in line names the same account.
   Afterwards open a new terminal, or run `Remove-Item Env:AZURE_CONFIG_DIR`, so your own
   `az` commands use `~/.azure` again.

The certificate is read by the Azure CLI only. Autopilot never reads the PEM file and
writes nothing about it to a setting, a log or a URL. When the certificate expires, upload
a new one in Entra ID, replace the PEM file and run step 3 again.

`"auth": "service-principal"` (option C) takes a client secret only, from the three
environment variables; it cannot use a certificate today. For a certificate use
`"auth": "az"` as above.

### Option C: service principal (client credentials)

For a machine that runs unattended, register an application (service principal) in
Microsoft Entra ID, add it to the Azure DevOps organisation as the agent identity, and set
`"auth": "service-principal"`. Autopilot asks Entra for a token with the client
credentials flow, scope `499b84ac-1321-427f-aa17-267ca6975798/.default`. The settings hold
only the **names** of three user environment variables, never their values:

| Setting | Default name | Holds |
|---|---|---|
| `tenantVariable` | `AUTOPILOT_ADO_TENANT_ID` | Tenant id or domain |
| `clientIdVariable` | `AUTOPILOT_ADO_CLIENT_ID` | Application (client) id |
| `clientSecretVariable` | `AUTOPILOT_ADO_CLIENT_SECRET` | Client secret |

Every name must start with `AUTOPILOT_`.

## 5. Settings in `.autopilot/autopilot.json`

The work item source and the publisher read the same settings block. Copy it into both:

```json
{
  "baseBranch": "main",
  "branchPrefix": "autopilot/",
  "modules": {
    "workItems": {
      "type": "azure-devops",
      "settings": {
        "organizationUrl": "https://dev.azure.com/contoso",
        "project": "Shop",
        "repository": "shop-api"
      }
    },
    "publisher": {
      "type": "azure-devops",
      "settings": {
        "organizationUrl": "https://dev.azure.com/contoso",
        "project": "Shop",
        "repository": "shop-api"
      }
    }
  }
}
```

| Setting | Required | Default | Meaning |
|---|---|---|---|
| `organizationUrl` | yes | | `https://dev.azure.com/<organisation>` |
| `project` | yes | | Project name or id |
| `repository` | for the publisher | | Repository name or id |
| `remote` | no | the project's top-level `remote` in `autopilot.json` (default `origin`) | The git remote that points to that repository. The project-level `remote` is also the remote that base resolution and doctor's freshness check compare the base branch with; a value set here wins for this module |
| `query` | no | see below | WIQL query that lists the items the agent may look at |
| `queryTag` | no | `autopilot` | Tag the default query selects. Ignored when `query` is set. A project set up in the UI stores `autopilot-<project key>` (ADR 0143). A project registered before the rename may store `dev-autopilot` here to keep its items |
| `tagPrefix` | no | `autopilot:` | Prefix of the triage tag |
| `recordTriage` | no | `remote` | `remote`: triage writes a tag and a comment on the work item. `local`: results stay in `.autopilot/out/triage/` and nothing is written to Azure DevOps (read-only) |
| `auth` | no | `pat` | `pat` (environment variable), `az` (Azure CLI) or `service-principal` (Entra client credentials, see option C) |
| `tokenVariable` | no | `AUTOPILOT_ADO_PAT` | Name of the environment variable; must start with `AUTOPILOT_` |
| `maxItems` | no | `50` | Most items the query may return for a run (1 to 500) |
| `stateMap` | no | none | Work item state to move to at a step, for example `agent-ready=Active; needs-human=New; in-progress=Active; draft-pr=Resolved`. A step that is not listed changes no state; items already Closed, Done, Removed or Completed are never moved |
| `azureConfigDir` | no | empty: the Azure CLI's default `~/.azure` | A folder for this project's own `az` sign-in (ADR 0141). An absolute path; a leading `~` is your home folder. It is passed as `AZURE_CONFIG_DIR` to every `az` run for the project (token, import, `autopilot ado mcp`). It must be outside the project folder. Sign in to it once: set `AZURE_CONFIG_DIR` to the folder, then run `az login` (for a service principal with a certificate: `az login --service-principal`, see option B) and check it with `az account show`. `autopilot doctor` shows the folder in use for `"auth": "az"` |
| `doneStates` | no | built-in: Closed, Done, Removed, Resolved, Completed | Work item states that mean the work is finished, as a list: `["Closed", "Removed", "Resolved"]`. An item in one of them is not listed as open, whatever the query returns; a list replaces the built-in one. See "Done states" below |

Default query: open items of the project (state not one of `doneStates`, or of the built-in
list) that have the tag of `queryTag`, newest first, at most `maxItems`:

```sql
SELECT [System.Id] FROM WorkItems
WHERE [System.TeamProject] = @project
  AND [System.State] NOT IN ('Closed', 'Done', 'Removed', 'Resolved', 'Completed')
  AND [System.Tags] CONTAINS 'autopilot'
ORDER BY [System.CreatedDate] DESC
```

An import can be limited to one release: `autopilot ado import --release <name>`, or the
field `release` in `POST /api/projects/{key}/azure-devops/import`. When the release has an
`iteration`, the query keeps its condition in parentheses and adds
`AND [System.IterationPath] UNDER '<iteration>'`. Write the iteration as the full path
(for example `Shop\2026\7.14`). A release without an iteration changes nothing; an unknown
name is an error and imports nothing.

Settings > Tasks and tracker and the setup wizard show who is signed in and offer three queries: items with the
project's tag (default), items assigned to the signed-in account (written out, never `@Me`) and custom WIQL.
`autopilot doctor` prints the signed-in account too.

So a person decides which items the agent may look at by adding the project's tag.
The name is chosen so that it does not start with the triage tag prefix `autopilot:`.

### Groups: epic and feature (read only)

The Tasks page of a tracker project groups the work items under their parents (ADR 0094). Autopilot reads one link type
for this: `System.LinkTypes.Hierarchy-Reverse` (the parent of an item), through the field `System.Parent`. It reads the
parent of each item the query returns, then the parent of that parent, up to six levels, even when the query itself does not
return them. Those parents are imported as read-only group rows (epic, feature) and never run as tasks. Other link types
(related, pull request, commit) do not affect the tree. When an item moves to another feature in Azure DevOps, the next
read moves it in the tree. An item without a known parent stays under "Ungrouped". Autopilot writes nothing to the tracker
for this, and the groups cannot be changed in Autopilot (no Move, no New sub-group); "Run N open" for a group takes its
open items.

### Images of a work item

When the pipeline reads a work item, it downloads the images of its description (and of the items it depends on) so the
agents can open them. Only attachments of the organization's host that are PNG, JPEG, GIF or WebP, at most 5 MB each and
20 per item, are read. The files go to the `images` folder of the task's run folder, outside the worktree. Any other
image is named in the prompt as not read.

### Done states

A team's process often has states that mean "the work is finished" which the query does not exclude: a
custom query may list only one or two states, and the names differ from process to process. An item in
such a state would be listed as open, triaged, offered to the pool and could raise a question for a person.

`doneStates` names those states for the project:

```json
"settings": {
  "organizationUrl": "https://dev.azure.com/contoso",
  "project": "Shop",
  "doneStates": ["Closed", "Removed", "Resolved", "Rejected", "Duplicate"]
}
```

- The value is a list of state names, none of them empty. Letter case and spaces around a name do not
  count. Any other value is reported with the other settings problems, and `autopilot doctor` prints the
  states in use on the line `azure devops: done states`.
- An item whose state is in the list is left out of the list of open items, so it is not triaged, the
  pool does not pick it, and it raises no question. Asked for by its number it is still returned, marked
  finished: triage of it by number is refused, and the pool drops it from its queue.
- `autopilot ado import` closes the local copy of an item it reads in one of these states. With
  `doneStates` set, the list replaces the built-in one (Closed, Done, Removed, Resolved, Completed).
- Without the setting the built-in list applies (Closed, Done, Removed, Resolved, Completed, ADR 0115): those
  items are left out of the open items as well. Set `doneStates` when your process names finished states
  differently, or when "Resolved" or "Completed" must stay open.
- The setting only filters what Autopilot reads. Nothing is written to Azure DevOps because of it.
Open task files in `.autopilot/tasks/` are not read while the work items come from Azure
DevOps; `autopilot doctor` warns when there are some. `autopilot triage --source local`
(also `implement` and `run`) uses them for one run; drafts of that run stay local.

The git remote must point to the same organisation over https (or ssh). The token is
only ever sent to the host of `organizationUrl`; a push to any other https host is
refused.

## 6. What the agent does in Azure DevOps

- **Reads** the items from the query: title, description, acceptance criteria, tags,
  state and type. The HTML of the description and the acceptance criteria is turned
  into plain text.
- **Keeps a copy of each listed item in the workspace** (ADR 0080): the task panel reads the
  text and history of an item from that copy. The web UI creates and updates the copies every
  time it reads the list from Azure DevOps, and closes the copy of an item the query no longer
  returns, so no import is needed to keep them current.
- **Reads the comments** of an item into the task text, so an answer to a triage question can be a work item comment
  (ADR 0123, ADR 0215). The limit: 12,000 characters of comments in all, the newest kept whole first, at most 20
  comments and at most 8,000 characters for one. A comment that was cut is named by `triage` and `implement` (author,
  date, characters left out). When one of the newest comments was cut, triage returns needs-human and asks you to split
  or shorten the comment, because limits come last.
- **Triage** replaces any tag that starts with `autopilot:` by `autopilot:agent-ready`
  or `autopilot:needs-human` (other tags stay) and adds one comment, marked
  "Written by Autopilot", with the reason, the acceptance criteria and the risk. For a
  badly described item the comment also has a "Detailed description (by Autopilot triage)"
  section; the Description field is never changed (ADR 0156).
  With `"recordTriage": "local"` it does neither: the result is only written to
  `.autopilot/out/triage/<id>.md` and `.json`, and the module sends no PATCH and no
  comment. Reading items still uses the query and batch endpoints (both POST requests
  that change nothing).
- **Publish** (only after the merge gate passed): pushes the agent branch
  (`autopilot/<id>`, never forced, no other branch) and opens a **draft** pull request (a normal one with
  `publisher.draft: false`, see below)
  `[autopilot] <title>` into the base branch, linked to the work item, with the same
  description as the local `PULL_REQUEST.md`. That includes the "Review guide" section (files to look at first,
  decisions, tests), which sits before the long detail sections, so it stays when the description is cut to the
  4000-character limit. It never sets auto-complete, never votes
  and never completes the pull request.

### Write-back in detail

Every write looks at the work item first, so running the same step again changes nothing:

| What | How it stays idempotent |
|---|---|
| Triage tag | The item's tags are compared; the patch is sent only if they differ. It is guarded by the revision, and retried once from a fresh read if someone else changed the item meanwhile |
| State | Only moved when `stateMap` has an entry for the step and the state differs |
| Assigned to | Compared with the current display name or sign-in name; an empty value clears it |
| Comments | Each comment ends with a visible line `ref:<kind>:<key>` (kinds `triage`, `needs-human`, `run-summary`, `pull-request`). The key is the run id (or the hash of the text). If a comment with that reference exists, nothing is posted. Every comment starts with "Written by Autopilot" |
| Link to the pull request | The item's links are read; an `ArtifactLink` to that pull request is added only if missing |
| Draft pull request | An open pull request from the same branch into the base branch is reused instead of a second one being created |

Pull requests are drafts unless the project says otherwise. The setting is at the top level of `autopilot.json`,
not in the module block, because it also covers the GitHub pull requests ([POOL.md](POOL.md), [KNOWLEDGE.md](KNOWLEDGE.md)):

```json
{ "publisher": { "draft": false } }
```

| Setting | Default | Meaning |
|---|---|---|
| `publisher.draft` | `true` | `false` opens a normal pull request, ready for review, so branch policies and pipelines that skip drafts act at once. |

With either value the publisher can create a pull request and change its title and description; it has no call
that marks one ready, votes, sets auto-complete or completes it. A person does that. An open pull request that is
reused keeps its state. `autopilot ado pr create` always makes a draft (ADR 0157).

### Comments on the work item at task events (`sync.writeBack`)

Autopilot can write to the work item of a task when something happens to the task in the pool: a comment from a
template, a tag, a state. It is off by default and has a preview mode that sends nothing (ADR 0073). The setting
is at the top level of `autopilot.json`, not in the module block, because it is the same for every tracker:

```json
{
  "sync": {
    "writeBack": {
      "mode": "preview",
      "events": {
        "started": { "comment": "Autopilot started task #{taskNumber}.", "state": "Active" },
        "pull-request": { "comment": "Draft pull request: {pullRequest}\nBranch: {branch}", "tag": "has-pr" },
        "needs-human": { "comment": "A person has to answer before the agent goes on:\n{reason}" },
        "merged": { "comment": "Merged into the integration branch. {pullRequest}" },
        "failed": { "comment": "The run failed: {reason}" }
      }
    }
  }
}
```

| Key | Meaning |
|---|---|
| `mode` | `off` (default): nothing. `preview`: what would be written is recorded on the task's history and nothing is sent. `on`: it is written |
| `events` | One rule per event: `queued`, `started`, `pull-request`, `needs-human`, `merged`, `done`, `failed`. An event without a rule writes nothing |
| `comment` | Plain text, one paragraph per line; https addresses become links. Placeholders: `{taskNumber}`, `{externalId}`, `{title}`, `{event}`, `{state}`, `{branch}`, `{pullRequest}`, `{reason}` (the question for `needs-human`, the reason for `failed`) |
| `tag` | One tag, added when the item does not have it |
| `state` | The exact state name of the work item type. An item already Closed, Done, Removed or Completed is never moved |

#### One setting for the in-progress and done states (`sync.writeBack.states`)

Instead of writing the `state` of two events by hand, name the two states once (ADR 0135):

```json
{ "sync": { "writeBack": { "mode": "on", "states": { "started": "Active", "done": "Resolved", "doneOn": "released" } } } }
```

| Key | Meaning |
|---|---|
| `states.started` (alias `inProgress`) | The state set when the pool or an implement run takes the task (event `started`) |
| `states.done` | The state set when the task counts as done |
| `states.doneOn` | Which event is "done": `pull-request` (draft pull request published), `merged` (into the integration branch) or `released` (in the base branch). Default `released`; the draft pull request is not "done" unless you say so |

- Names are the exact state names of the work item type. A `state` written by hand in `events.<event>` wins for that event.
- Forward only: an item that is already in `states.done` is not moved back to `states.started`, and an item already
  Closed, Done, Removed or Completed is left alone. The task history says why.
- Same safety as the rest of `sync.writeBack`: `preview` records both moves and sends nothing, a repeat changes
  nothing, a failed write stays pending and never fails the run. Writes use the credentials the sync already uses
  (the `publisher` block first, then the work item module's `auth`); the setting adds no identity.
- `modules.*.settings.stateMap` (the older mechanism of the triage and implement pipeline) still works unchanged;
  `autopilot doctor` warns when it is set together with `states`, because the two can disagree (`draft-pr=Resolved`
  moves the item when the draft pull request appears). Remove `stateMap` once `states` says what you want.
- GitHub issues ignore `states` (one note per write on the task history); nothing is written to a GitHub issue for a state.

- **Which item**: the task's external id, which is the work item number for an imported item. A task without one is
  not written back.
- **Who writes**: the identity of the module's `auth` setting. The `modules.publisher` block wins over
  `modules.workItems`, so `"auth": "service-principal"` in the publisher block makes the service principal the author
  of the comments while the items are still read with another sign-in.
- **Once**: one event of one task writes one comment. The comment ends with `ref:event:<key>`; when that line is
  already on the item nothing is posted, also after a restart or a retry.
- **Retries**: a failed write is tried again after 5 s, 30 s, 2 min and 10 min beside the pool, and again when the
  next pool run starts. The pool never waits for it.
- **Where to see it**: the History tab of the task lists every write, preview, refusal and failure with the comment
  text. `autopilot sync write-back [--limit N]` lists the last ones of the project with their result (`sent`,
  `preview`, `pending`, `failing`, `refused`).
- A comment in which a token, key, password or connection string is found is refused and not sent.
- Start with `"mode": "preview"`, run the pool, read the history of a task, then set `"mode": "on"`. Events seen in
  preview are not sent afterwards.

### Intake on a schedule (`intake.azureDevOps`)

A work item filed in Azure DevOps (by a person, or by a scheduled watch that files bugs) can be imported and triaged without
anyone running `autopilot ado import`. The setting is off by default:

```json
"intake": { "azureDevOps": { "enabled": true, "intervalMinutes": 30, "autoQueue": "master" } }
```

- `intervalMinutes` is 5 to 1440 (default 30). `autoQueue` is `off`, `agent-ready` or `master`, with the same meaning as
  `intake.github.autoQueue` (ADR 0116); absent behaves as `master`, and the project-level `autoQueue` guards `agent-ready`.
- With `enabled: true` the project has the built-in automation `ado-intake` on the Automations page, with its own scheduler job.
  Turning the setting off removes the automation and its job.
- Each run imports the query as `autopilot ado import` does (read only), triages every item that is not triaged or whose text
  changed (within the pool's daily agent-run budget; the rest waits for the next run), and in Autopilot mode with the pool master
  on lets the master decide for agent-ready items, with Undo. The summary is on the Automations page. A run with nothing new
  changes nothing.
- Settings, "Tasks and tracker", shows the switch, the interval, auto queue, the last check and a "Check now" button, which starts
  one run at once (`autopilot schedule run ado-intake`).
- A run whose sign-in or import fails writes its error to the Inbox and changes no task. Azure DevOps is only read, apart from
  what triage already writes (`recordTriage`). Decision: ADR 0175.

## 7. Looking at the query and checking the connection

```powershell
autopilot ado preview --project shop            # first 25 items the configured query reads
autopilot ado preview --project shop --skip 25  # next page
autopilot ado preview --project shop --query "SELECT [System.Id] FROM WorkItems WHERE [System.State] = 'New'"
autopilot ado check --project shop              # sign-in, query, read, write, git rights, branch policy
```

`preview` reads at most 200 items of a query and shows 1 to 100 per page; it changes nothing. `check`
prints one line per check, with a fix when it did not pass, and `--json` gives the same for a program.
The write check asks Azure DevOps to validate an update of one item and saves nothing.

To give a Claude Code session read access to the same work items, pull requests and branches, see
[AZURE-DEVOPS-MCP.md](AZURE-DEVOPS-MCP.md) (`autopilot ado mcp`).

### Troubleshooting: "Failed to load python executable."

Symptom: `az` works in your shell, but Autopilot reports that the Azure CLI did not return a token
and shows "Failed to load python executable." Cause: on Windows, `az.cmd` started by its bare name from
another process cannot find its own folder and exits with code 1 (a plain .NET `Process.Start("az.cmd")`
does the same). Autopilot now looks `az.cmd` up on `PATH` and starts it by its full path. If you
still see it, check that `az` is on `PATH` for the process that runs Autopilot, and that
`PYTHONHOME` and `PYTHONPATH` are not meant for another Python (they are removed for the child anyway).
When a start fails, the message includes the first line of what the CLI printed.

## 8. Service types (for a UI or another module)

The module's public services, all behind interfaces and built by `AzureDevOpsModule.Create`:

| Interface | Methods |
|---|---|
| `IAzureDevOpsReader` | `PreviewAsync(WorkItemPreviewRequest)`, `LoadAsync(id)` (fields, comments, links) |
| `IAzureDevOpsWriteback` | `RecordTriageAsync`, `AddTagAsync`, `PostCommentAsync`, `TransitionAsync`, `AssignAsync`, `LinkPullRequestAsync`; comment builders for needs-human questions and run summaries |
| `IAzureDevOpsPullRequests` | `EnsureDraftAsync`, `UpdateDescriptionAsync` |
| `IAzureDevOpsConnectionChecker` | `CheckAllAsync`, `CheckSignInAsync`, `CheckQueryAsync`, `CheckWorkItemReadAsync`, `CheckWorkItemWriteAsync`, `CheckGitPermissionsAsync`, `GetBranchPolicySummaryAsync` |

They map onto the tracker-neutral `IWorkItemTracker` (`Autopilot.Core.Tasks`, see docs/TRACKERS.md) like
this; the adapter itself is the next step and has not been written:

| `IWorkItemTracker` | Azure DevOps module |
|---|---|
| `ReadAsync` | `Reader.PreviewAsync` pages over the configured query, then `Reader.LoadAsync` per item |
| `WriteAsync` `Labels` | `Writeback.AddTagAsync` for each missing tag (other tags stay) |
| `WriteAsync` `Comments` | `Writeback.PostCommentAsync` with a kind and key per comment |
| `WriteAsync` `Closed` | `Writeback.TransitionAsync` (only if `stateMap` names a state) |
| `WriteAsync` `DraftLink` | `Writeback.LinkPullRequestAsync`, after `PullRequests.EnsureDraftAsync` |
| connection test (wizard, doctor) | `Checks.CheckAllAsync` |

## 9. `autopilot doctor`

| Check | OK when |
|---|---|
| Triage results | Always OK; says whether `recordTriage` is `remote` (tags and a comment) or `local` (nothing written) |
| Done states | Always OK; names the states of `doneStates`, or says the built-in states are used |
| Azure DevOps token | The environment variable is set, or `az` returns a token |
| Azure DevOps project | The project can be read with the token |
| Signed-in account | Always OK when it can be read; names the account Azure DevOps sees. For a person the rights checks below advise a separate agent identity instead of "set to Deny" (ADR 0149) |
| Work item query | The query runs; shows how many items match and the tag used (`autopilot` for the default query, or "custom query") |
| Azure DevOps repository | The repository can be read |
| Agent can Contribute / Create branch / Contribute to pull requests | The identity has the right |
| Agent cannot force push, edit policies, manage permissions, bypass policies when pushing, bypass policies when completing pull requests | The identity does **not** have the right; each one it has is a FAIL with the fix |
| Azure DevOps: read work items / write work items | One item can be read, and Azure DevOps accepts an update of it (validated, not saved) |
| Target branch needs a human approval | One line per branch pull requests are opened into: the base branch, the branch of each release that is not shipped, and the final pull request target of the integration branch. Each needs an enabled, required "Minimum number of reviewers" policy with at least 1 reviewer, where the author's vote does not count |

The rights are checked for the identity behind the token, with administrators not
treated as always allowed. If the token is not allowed to run the permission check,
those lines show SKIP; check the table in step 2 by hand.

## API reference

Written against Microsoft's public REST API documentation, api-version 7.1:

- [Wiql - Query By Wiql](https://learn.microsoft.com/rest/api/azure/devops/wit/wiql/query-by-wiql?view=azure-devops-rest-7.1)
- [Work Items - Get Work Items Batch](https://learn.microsoft.com/rest/api/azure/devops/wit/work-items/get-work-items-batch?view=azure-devops-rest-7.1)
- [Work Items - Update](https://learn.microsoft.com/rest/api/azure/devops/wit/work-items/update?view=azure-devops-rest-7.1)
- [Comments - Add Comment](https://learn.microsoft.com/rest/api/azure/devops/wit/comments/add-comment?view=azure-devops-rest-7.1) (7.1-preview.4)
- [Projects - Get](https://learn.microsoft.com/rest/api/azure/devops/core/projects/get?view=azure-devops-rest-7.1)
- [Repositories - Get Repository](https://learn.microsoft.com/rest/api/azure/devops/git/repositories/get-repository?view=azure-devops-rest-7.1)
- [Pull Requests - Create](https://learn.microsoft.com/rest/api/azure/devops/git/pull-requests/create?view=azure-devops-rest-7.1)
- [Comments - Get Comments](https://learn.microsoft.com/rest/api/azure/devops/wit/comments/get-comments?view=azure-devops-rest-7.1) (7.1-preview.4)
- [Pull Requests - Get Pull Requests](https://learn.microsoft.com/rest/api/azure/devops/git/pull-requests/get-pull-requests?view=azure-devops-rest-7.1) and Update
- [Policy Configurations - Get (Git)](https://learn.microsoft.com/rest/api/azure/devops/git/policy-configurations/get?view=azure-devops-rest-7.1)
- [Permissions - Has Permissions](https://learn.microsoft.com/rest/api/azure/devops/security/permissions/has-permissions?view=azure-devops-rest-7.1)
- [Security Namespaces - Query](https://learn.microsoft.com/rest/api/azure/devops/security/security-namespaces/query?view=azure-devops-rest-7.1) (Git Repositories bits)
- [Security namespace and permission reference](https://learn.microsoft.com/azure/devops/organizations/security/namespace-reference)
