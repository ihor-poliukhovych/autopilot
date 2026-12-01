using Autopilot.Core.Notifications;
using Autopilot.Core.Tasks;
using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Tests.Notifications;

/// <summary>A failed delivery is shown on the task: its history is what `task show` and the task page list (#602, slice 2).</summary>
public sealed class WebhookFailureTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly LocalTaskService _tasks;

    public WebhookFailureTests() => _tasks = new LocalTaskService(new Workspace.Workspace(Path.Combine(_temp, "ws")), "demo");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    [Fact]
    public void A_failed_delivery_is_written_to_the_task_history()
    {
        var task = _tasks.Add("Notify me");
        var delivery = new WebhookDelivery(true, false, 500, "The webhook answered HTTP 500.", 3);

        Assert.True(WebhookFailure.Record(_tasks, task.Id, "failed", delivery));

        var entry = Assert.Single(_tasks.Show(task.Number)!.History, h => h.Kind == LocalTaskService.HistoryKind.Webhook);
        Assert.Contains("failed after 3 attempt(s)", entry.Summary);
        Assert.Contains("HTTP 500", entry.Summary);
    }

    [Fact]
    public async Task The_secret_never_reaches_the_task_history_that_task_show_prints()
    {
        const string key = "history-secret";
        var task = _tasks.Add("Notify me");
        var notifier = new WebhookNotifier(
            new HttpClient(new Throwing(key)), () => new Autopilot.Core.Config.WebhookConfig { Url = "https://hooks.example/x" },
            (_, _) => Task.FromResult<string?>("T"), null,
            (id, state, d) => WebhookFailure.Record(_tasks, id, state, d), (_, _) => Task.CompletedTask, _ => key);

        await notifier.NotifyAsync(task.Id, "failed", null, CancellationToken.None);

        var history = _tasks.Show(task.Number)!.History;
        Assert.Contains(history, h => h.Kind == LocalTaskService.HistoryKind.Webhook);
        Assert.DoesNotContain(history, h => h.Summary.Contains(key, StringComparison.Ordinal));
    }

    private sealed class Throwing(string text) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("refused " + text);
    }

    [Fact]
    public void An_id_that_is_not_a_local_task_or_no_task_service_records_nothing_and_does_not_throw()
    {
        var delivery = new WebhookDelivery(true, false, null, "x", 3);

        Assert.False(WebhookFailure.Record(_tasks, "AB#12", "failed", delivery));
        Assert.False(WebhookFailure.Record(null, "1", "failed", delivery));
    }
}
