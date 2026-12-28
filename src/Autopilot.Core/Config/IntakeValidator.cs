namespace Autopilot.Core.Config;

/// <summary>Checks of the webhook notifications, the pull request feedback and the GitHub, Azure DevOps and HTTP intakes.</summary>
internal static class IntakeValidator
{
    public static void Webhook(WebhookConfig? webhook, List<string> problems)
    {
        if (webhook is null)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(webhook.Url)
            && !(Uri.TryCreate(webhook.Url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)))
        {
            problems.Add("notifications.webhook.url must be a full http or https address, or left out to turn notifications off.");
        }

        foreach (var name in webhook.Events ?? [])
        {
            if (!WebhookEvents.All.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                problems.Add($"notifications.webhook.events entry \"{name}\" is unknown. Use any of: {string.Join(", ", WebhookEvents.All)}.");
            }
        }
    }

    public static void Github(GithubIntakeConfig? github, List<string> problems)
    {
        if (github is null)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(github.Repository) && !GithubIntakeConfig.IsRepository(github.Repository))
        {
            problems.Add("intake.github.repository must look like owner/name, for example \"acme/widgets\".");
        }

        if (github.Enabled && string.IsNullOrWhiteSpace(github.Repository))
        {
            problems.Add("intake.github is on but intake.github.repository is empty. Set it to owner/name or switch the intake off.");
        }

        foreach (var label in github.Labels ?? [])
        {
            if (!GithubIntakeConfig.IsLabel(label))
            {
                problems.Add($"intake.github.labels entry \"{label}\" is not a plain label name.");
            }
        }

        if (github.Enabled && (github.Labels is null || github.Labels.Count == 0))
        {
            problems.Add("intake.github.labels is empty. List at least one label (for example bug).");
        }

        if (github.AutoQueue is not null && !IntakeAutoQueue.IsValid(github.AutoQueue))
        {
            problems.Add($"intake.github.autoQueue must be one of {string.Join(", ", IntakeAutoQueue.All)}; got \"{github.AutoQueue}\".");
        }

        if (github.IntervalMinutes is < GithubIntakeConfig.MinIntervalMinutes or > GithubIntakeConfig.MaxIntervalMinutes)
        {
            problems.Add($"intake.github.intervalMinutes must be between {GithubIntakeConfig.MinIntervalMinutes} and {GithubIntakeConfig.MaxIntervalMinutes}.");
        }
    }

    public static void PullRequestFeedback(PullRequestFeedbackConfig? feedback, List<string> problems)
    {
        if (feedback is null)
        {
            return;
        }

        foreach (var author in feedback.AllowedAuthors ?? [])
        {
            if (!PullRequestFeedbackConfig.IsLogin(author))
            {
                problems.Add($"pullRequests.feedback.allowedAuthors entry \"{author}\" is not a GitHub login.");
            }
        }

        if (feedback.MaxRounds is < 1 or > PullRequestFeedbackConfig.MaxRoundsCeiling)
        {
            problems.Add($"pullRequests.feedback.maxRounds must be between 1 and {PullRequestFeedbackConfig.MaxRoundsCeiling}.");
        }
    }

    public static void AzureDevOps(AzureDevOpsIntakeConfig? ado, List<string> problems)
    {
        if (ado is null)
        {
            return;
        }

        if (ado.AutoQueue is not null && !IntakeAutoQueue.IsValid(ado.AutoQueue))
        {
            problems.Add($"intake.azureDevOps.autoQueue must be one of {string.Join(", ", IntakeAutoQueue.All)}; got \"{ado.AutoQueue}\".");
        }

        if (ado.IntervalMinutes is < GithubIntakeConfig.MinIntervalMinutes or > GithubIntakeConfig.MaxIntervalMinutes)
        {
            problems.Add($"intake.azureDevOps.intervalMinutes must be between {GithubIntakeConfig.MinIntervalMinutes} and {GithubIntakeConfig.MaxIntervalMinutes}.");
        }
    }

    public static void Http(HttpIntakeConfig? http, List<string> problems)
    {
        if (http is null)
        {
            return;
        }

        if (http.Url is not null && !HttpIntakeConfig.IsUrl(http.Url))
        {
            problems.Add("intake.http.url must be an https address (http only for this machine itself) without a user name or password.");
        }

        if (http.TokenEnvVar is not null && !HttpIntakeConfig.IsTokenEnvVar(http.TokenEnvVar))
        {
            problems.Add($"intake.http.tokenEnvVar must be the name of an environment variable that starts with {HttpIntakeConfig.TokenEnvVarPrefix}, never the token itself.");
        }

        if (http.Enabled)
        {
            foreach (var (key, value) in new[] { ("url", http.Url), ("project", http.Project), ("tokenEnvVar", http.TokenEnvVar), ("runner", http.Runner) })
            {
                if (string.IsNullOrWhiteSpace(value))
                {
                    problems.Add($"intake.http.{key} is required when intake.http.enabled is true.");
                }
            }
        }

        if (http.AutoQueue is not null && !IntakeAutoQueue.IsValid(http.AutoQueue))
        {
            problems.Add($"intake.http.autoQueue must be one of {string.Join(", ", IntakeAutoQueue.All)}; got \"{http.AutoQueue}\".");
        }

        if (http.IntervalSeconds is < HttpIntakeConfig.MinIntervalSeconds or > HttpIntakeConfig.MaxIntervalSeconds)
        {
            problems.Add($"intake.http.intervalSeconds must be between {HttpIntakeConfig.MinIntervalSeconds} and {HttpIntakeConfig.MaxIntervalSeconds}.");
        }

        if (http.LeaseSeconds is < HttpIntakeConfig.MinLeaseSeconds or > HttpIntakeConfig.MaxLeaseSeconds)
        {
            problems.Add($"intake.http.leaseSeconds must be between {HttpIntakeConfig.MinLeaseSeconds} and {HttpIntakeConfig.MaxLeaseSeconds}.");
        }
    }
}
