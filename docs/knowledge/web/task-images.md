# Images in task descriptions

- Files: `<workspace>/projects/<key>/attachments/<32 hex>.<png|jpg|gif|webp>`, store `TaskAttachments`
  (`src/Autopilot.Core/Tasks/TaskAttachments.cs`). In the text: `![alt](attachment:<name>)`. 5 MB, type by first bytes.
- HTTP (`AttachmentEndpoints.cs`): `POST /api/projects/<key>/attachments` (raw bytes), `GET .../attachments/<name>`.
- UI: `wwwroot/js/attachments.js`. `imageInput(textarea, { key })` gives paste, drop, picker and previews (await
  `settled()` before saving); `descriptionNodes(text, key)` shows a plain-text description;
  `renderMarkdown(text, { project })` shows images in the editor preview. Remote images are never loaded.
- Agents: `LocalTaskWorkItemSource` fills `WorkItem.Images`; `PromptLibrary` lists the files; the pipeline passes
  them as `AgentRunRequest.ReadableFiles`, and the hook allows only `Read` of exactly those paths (D-060).
- A new pipeline step that starts an agent must pass `images: item.Images` to `RunAgentAsync`, or the agent is told
  nothing it can open.
- CLI: `autopilot task add --image <file>` stores and appends the reference; `task show` prints each image's file.
