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
    public string? Clone => settings.Get(CloneName) is { Length: > 0 } v ? v : null;

    public void SetClone(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            settings.Remove(CloneName);
        }
        else
        {
            settings.Set(CloneName, path.Trim());
        }
    }

    public static readonly TimeSpan Interval = TimeSpan.FromHours(24);

    /// <summary>On unless it was switched off.</summary>
    public bool Enabled => !(settings.Get(CheckName) is { } v && (v.Equals("false", StringComparison.OrdinalIgnoreCase) || v == "0" || v.Equals("off", StringComparison.OrdinalIgnoreCase)));

    public void SetEnabled(bool on) => settings.Set(CheckName, on ? "true" : "false");

    public DateTimeOffset? CheckedAt =>
        DateTimeOffset.TryParse(settings.Get(CheckedAtName), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? at : null;

    /// <summary>True when the check is on and the last one was more than a day ago (or never happened).</summary>
    public bool Due(DateTimeOffset now) => Enabled && (CheckedAt is not { } at || now - at >= Interval || at > now);

    /// <summary>The finding of the last check, or null when it found nothing newer.</summary>
    public UpdateInfo? Cached()
    {
        if (settings.Get(LatestName) is not { Length: > 0 } json)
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
        settings.Remove(LatestName);
        settings.Remove(CheckedAtName);
    }

    /// <summary>Stores the time of this check. A check that could not answer keeps the older finding.</summary>
    public void Record(UpdateCheck check, DateTimeOffset now)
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
    }
}
