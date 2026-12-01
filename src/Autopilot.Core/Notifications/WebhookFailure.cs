using Autopilot.Core.Tasks;

namespace Autopilot.Core.Notifications;

/// <summary>Puts a failed webhook delivery on the task: its history, which `task show` and the task page both list.</summary>
public static class WebhookFailure
{
    public static string Summary(string state, WebhookDelivery delivery) =>
        $"Webhook for state {state} failed after {delivery.Attempts} attempt(s): {delivery.Error}";

    /// <summary>Returns true when the task is a local task and the entry was written. Never throws.</summary>
    public static bool Record(LocalTaskService? tasks, string taskId, string state, WebhookDelivery delivery)
    {
        if (tasks is null || !LocalTaskService.TryParseNumber(taskId, out var number))
        {
            return false;
        }

        try
        {
            tasks.AppendHistory(number, LocalTaskService.HistoryKind.Webhook, Summary(state, delivery));
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
