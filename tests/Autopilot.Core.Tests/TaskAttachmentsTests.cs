using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Local;
using Autopilot.Core.Policy;
using Autopilot.Core.Prompts;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>The images of task descriptions: the store, what a work item carries, the prompt and the read exception.</summary>
public sealed class TaskAttachmentsTests : IDisposable
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];

    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private LocalTaskService Service(string project = "demo") => new(new Ws(Path.Combine(_temp, "ws")), project);

    [Fact]
    public void An_image_is_stored_in_the_projects_folder_under_a_name_made_from_its_content()
    {
        var store = Service().Attachments;

        var name = store.Save(Png);

        Assert.Matches("^[0-9a-f]{32}\\.png$", name);
        Assert.Equal(Path.Combine(_temp, "ws", "projects", "demo", "attachments", name), store.Find(name));
        Assert.Equal(Png, File.ReadAllBytes(store.Find(name)!));
        Assert.Equal(name, store.Save(Png));
        Assert.Single(Directory.GetFiles(store.Folder));
        Assert.Null(Service("other").Attachments.Find(name));
    }

    [Theory]
    [InlineData(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }, ".jpg", "image/jpeg")]
    [InlineData(new byte[] { (byte)'G', (byte)'I', (byte)'F', (byte)'8', (byte)'9', (byte)'a' }, ".gif", "image/gif")]
    [InlineData(new byte[] { (byte)'G', (byte)'I', (byte)'F', (byte)'8', (byte)'7', (byte)'a' }, ".gif", "image/gif")]
    [InlineData(new byte[] { (byte)'R', (byte)'I', (byte)'F', (byte)'F', 4, 0, 0, 0, (byte)'W', (byte)'E', (byte)'B', (byte)'P' }, ".webp", "image/webp")]
    public void The_type_comes_from_the_first_bytes(byte[] content, string extension, string contentType)
    {
        var name = Service().Attachments.Save(content);

        Assert.EndsWith(extension, name, StringComparison.Ordinal);
        Assert.Equal(contentType, TaskAttachments.ContentType(name));
    }

    [Theory]
    [InlineData("")]
    [InlineData("<svg xmlns=\"http://www.w3.org/2000/svg\" onload=\"alert(1)\"/>")]
    [InlineData("<html><script>alert(1)</script></html>")]
    [InlineData("RIFF0000WAVE")]
    [InlineData("MZ not an image")]
    public void Anything_but_the_four_image_types_is_refused(string content)
    {
        var store = Service().Attachments;

        var error = Assert.Throws<WorkspaceException>(() => store.Save(System.Text.Encoding.ASCII.GetBytes(content)));

        Assert.Contains("PNG, JPEG, GIF or WebP", error.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(store.Folder));
    }

    [Fact]
    public void The_size_is_limited()
    {
        var store = Service().Attachments;
        var content = new byte[TaskAttachments.MaxBytes + 1];
        Png.CopyTo(content, 0);

        Assert.Contains("larger than 5 MB", Assert.Throws<WorkspaceException>(() => store.Save(content)).Message, StringComparison.Ordinal);
        Assert.EndsWith(".png", store.Save(content.AsSpan(0, TaskAttachments.MaxBytes)), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("../autopilot.db")]
    [InlineData("..\\..\\autopilot.db")]
    [InlineData("0123456789abcdef0123456789abcdef.svg")]
    [InlineData("0123456789ABCDEF0123456789ABCDEF.png")]
    [InlineData("0123456789abcdef0123456789abcdef.png\n")]
    [InlineData("0123456789abcdef0123456789abcdef.png:stream")]
    [InlineData("x/0123456789abcdef0123456789abcdef.png")]
    [InlineData("")]
    public void Only_names_the_store_can_make_are_looked_up(string name)
    {
        Assert.False(TaskAttachments.IsValidName(name));
        Assert.Null(Service().Attachments.Find(name));
    }

    [Fact]
    public void A_description_names_its_images_once_each_and_missing_files_are_left_out()
    {
        var store = Service().Attachments;
        var name = store.Save(Png);
        var missing = new string('a', 32) + ".png";
        var body = $"Look: ![shot](attachment:{name}) and again ![x](attachment:{name})\n![gone](attachment:{missing})\n![bad](attachment:../x.png) ![long](attachment:{name}x)";

        Assert.Equal([name, missing], TaskAttachments.ReferencedNames(body));
        var image = Assert.Single(store.ImagesIn(body));
        Assert.Equal(new WorkItemImage(name, store.Find(name)!), image);
        Assert.Equal($"![a shot](attachment:{name})", TaskAttachments.Markdown("a [shot]\n", name));
        Assert.Equal($"![image](attachment:{name})", TaskAttachments.Markdown("()", name));
    }

    [Fact]
    public async Task The_work_item_of_a_task_carries_its_images_to_the_agent_prompts()
    {
        var tasks = Service();
        var name = tasks.Attachments.Save(Png);
        tasks.Add("Match the design", $"Like this: ![design](attachment:{name})");
        tasks.Add("No picture", "Text only.");
        var source = new LocalTaskWorkItemSource(tasks, new TriageStore(_temp, Path.Combine(_temp, "data")));

        var item = (await source.GetAsync("1", CancellationToken.None))!;
        var listed = await source.ListOpenAsync(CancellationToken.None);

        var path = tasks.Attachments.Find(name)!;
        Assert.Equal(path, Assert.Single(item.Images!).Path);
        Assert.Equal(path, Assert.Single(listed[0].Images!).Path);
        Assert.Empty(listed[1].Images!);

        var triage = new TriageResult(TriageLabel.AgentReady, "ok", ["x"], RiskLevel.Low);
        foreach (var prompt in new[]
        {
            PromptLibrary.TriagePrompt(item),
            PromptLibrary.ImplementerPrompt(item, triage, ["src/**"], new CommandsConfig()),
            PromptLibrary.ReviewerPrompt(item, triage, "diff"),
            PromptLibrary.RedTestPrompt(item, triage, ["tests/**"], new CommandsConfig()),
        })
        {
            Assert.Contains($"- `attachment:{name}` is the file `{path}`", prompt, StringComparison.Ordinal);
            Assert.Contains(PromptLibrary.ImageRule, prompt, StringComparison.Ordinal);
        }

        Assert.DoesNotContain(PromptLibrary.ImageRule, PromptLibrary.TriagePrompt(listed[1]), StringComparison.Ordinal);
        Assert.Contains(path, PromptLibrary.TriagePrompt(listed[1], dependencies: [new("1", false, item.Title, item.Body, item.Images)]), StringComparison.Ordinal);
    }

    [Fact]
    public void The_hook_lets_Read_open_exactly_the_listed_images_outside_the_worktree()
    {
        var store = Service().Attachments;
        var name = store.Save(Png);
        var path = store.Find(name)!;
        var other = store.Find(store.Save([0xFF, 0xD8, 0xFF, 0xE0]))!;
        var worktree = Path.Combine(_temp, "wt");
        var policy = new ToolPolicy(AgentRole.Implementer, worktree, ["Read", "Grep", "Glob", "Edit", "Write"], ["**"], [], [], 100,
            Path.Combine(_temp, "counter"), ReadableFiles: [path]);

        PolicyDecision Eval(string tool, object input, ToolPolicy? with = null) =>
            ToolPolicyEvaluator.Evaluate(new ToolCall(tool, JsonSerializer.SerializeToElement(input)), with ?? policy, 1);

        Assert.True(Eval("Read", new { file_path = path }).Allowed);
        Assert.True(Eval("Read", new { file_path = path.Replace('\\', '/') }).Allowed);

        Assert.False(Eval("Read", new { file_path = other }).Allowed);
        Assert.False(Eval("Read", new { file_path = Path.Combine(store.Folder, "..", "..", "..", "autopilot.db") }).Allowed);
        Assert.False(Eval("Read", new { file_path = store.Folder }).Allowed);
        Assert.False(Eval("Read", new { file_path = path + ":stream" }).Allowed);
        Assert.False(Eval("Read", new { file_path = Path.GetRelativePath(worktree, path) }).Allowed);
        Assert.False(Eval("Read", new { file_path = path, path = store.Folder }).Allowed);
        Assert.False(Eval("Grep", new { pattern = "x", path }).Allowed);
        Assert.False(Eval("Glob", new { pattern = "*", path = store.Folder }).Allowed);
        Assert.False(Eval("Edit", new { file_path = path }).Allowed);
        Assert.False(Eval("Write", new { file_path = path }).Allowed);
        Assert.False(Eval("Read", new { file_path = path }, policy with { ReadableFiles = null }).Allowed);
        Assert.False(Eval("Read", new { file_path = path }, policy with { AllowedTools = ["Grep"] }).Allowed);
        Assert.False(ToolPolicyEvaluator.Evaluate(new ToolCall("Read", JsonSerializer.SerializeToElement(new { file_path = path })), policy, 101).Allowed);
    }
}
