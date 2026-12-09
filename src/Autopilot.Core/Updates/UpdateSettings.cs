using System.Globalization;
using System.Text.Json;
using Autopilot.Core.Workspace;

namespace Autopilot.Core.Updates;

/// <summary>The workspace values of the update check: the off-switch, when it last asked, and what it found.</summary>
public sealed class UpdateSettings(WorkspaceSettings settings)
{
    public const string CheckName = "update.check";
    public const string CheckedAtName = "update.checkedAt";
    public const string LatestName = "update.latest";
    public const string CloneName = "update.clone";

    /// <summary>The clone the person chose in Settings (or by <c>autopilot update --clone</c>); null when none was chosen.</summary>
    public string? Clone => Read(CloneName) is { Length: > 0 } v ? v : null;

    /// <summary>
    /// True once a read or write found the workspace database newer than this build understands. The settings then read as
    /// not set and writes are skipped, so <c>autopilot update</c> can still run and install the newer build.
    /// </summary>
    public bool DatabaseTooNew { get; private set; }

    private string? Read(string name)
    {
        try
        {
            return settings.Get(name);
        }
        catch (WorkspaceTooNewException)
        {
            DatabaseTooNew = true;
            return null;
        }
    }

    private void Write(Action action)
    {
        try
        {
            action();
        }
        catch (WorkspaceTooNewException)
        {
            DatabaseTooNew = true;
        }
    }

    public void SetClone(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            Write(() => settings.Remove(CloneName));
        }
        else
        {
            Write(() => settings.Set(CloneName, path.Trim()));
        }
    }

    public static readonly TimeSpan Interval = TimeSpan.FromHours(24);

    /// <summary>On unless it was switched off.</summary>
    public bool Enabled => !(Read(CheckName) is { } v && (v.Equals("false", StringComparison.OrdinalIgnoreCase) || v == "0" || v.Equals("off", StringComparison.OrdinalIgnoreCase)));

    public void SetEnabled(bool on) => Write(() => settings.Set(CheckName, on ? "true" : "false"));

    public DateTimeOffset? CheckedAt =>
        DateTimeOffset.TryParse(Read(CheckedAtName), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? at : null;

    /// <summary>True when the check is on and the last one was more than a day ago (or never happened).</summary>
    public bool Due(DateTimeOffset now) => Enabled && (CheckedAt is not { } at || now - at >= Interval || at > now);

    /// <summary>The finding of the last check, or null when it found nothing newer.</summary>
    public UpdateInfo? Cached()
    {
        if (Read(LatestName) is not { Length: > 0 } json)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<UpdateInfo>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Drops the finding and the time of the last check, so the daily check is due again.</summary>
    public void Forget()
    {
        Write(() =>
        {
            settings.Remove(LatestName);
            settings.Remove(CheckedAtName);
        });
    }

    /// <summary>Stores the time of this check. A check that could not answer keeps the older finding.</summary>
    public void Record(UpdateCheck check, DateTimeOffset now)
    {
        Write(() =>
        {
            settings.Set(CheckedAtName, now.ToString("O", CultureInfo.InvariantCulture));
            switch (check.Outcome)
            {
                case UpdateOutcome.Available when check.Latest is { } latest:
                    settings.Set(LatestName, JsonSerializer.Serialize(latest));
                    break;
                case UpdateOutcome.UpToDate:
                    settings.Remove(LatestName);
                    break;
            }
        });
    }
}
