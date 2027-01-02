using Autopilot.Core.Workspace;

namespace Autopilot.Web;

/// <summary>
/// One row of the Settings list of Claude Code sign-ins (ADR 0074): <paramref name="State"/> is <c>ready</c>, <c>limit</c>
/// (at its usage limit until <paramref name="Until"/>), <c>plan-ended</c> (its plan ended or a payment is due; tried again at <paramref name="Until"/>) or <c>signed-out</c>. <paramref name="DeletesFolder"/> is true when removing
/// it also deletes its folder (a folder Autopilot made inside its sign-ins root).
/// </summary>
public sealed record SignInView(
    string Name, bool IsDefault, string? ConfigFolder, string State, DateTimeOffset? Until, string? Reason, DateTimeOffset? LastUse, bool CanRemove, bool DeletesFolder,
    SignInUsageView? Usage = null);

/// <summary>
/// The usage of a sign-in (ADR 0331). Present only for a current reading: an old one is never shown. <paramref name="Blocked"/> is
/// <c>session</c> or <c>week</c> when the sign-in gets no new run while another has room; <paramref name="LimitPercent"/> is the setting.
/// </summary>
public sealed record SignInUsageView(
    double? SessionPercent, DateTimeOffset? SessionResetsAt, double? WeekPercent, DateTimeOffset? WeekResetsAt, DateTimeOffset ReadAt, string? Blocked, int LimitPercent);

/// <summary>The answer to "Add a sign-in": the new row and how the login started in its own folder.</summary>
public sealed record SignInAdded(SignInView SignIn, ClaudeLoginStart Login);

/// <summary>The answer to "Check" on one sign-in: its row and the account the real call found.</summary>
public sealed record SignInChecked(SignInView SignIn, ClaudeAccountView Account);

/// <summary>The answer to removing a sign-in: <paramref name="FolderDeleted"/> is true only for a folder Autopilot made inside its own sign-ins root.</summary>
public sealed record SignInRemoved(string Name, bool FolderDeleted);

/// <summary>The sign-ins of the workspace as the Settings page shows and changes them (ADR 0074 part 4).</summary>
public sealed class SignInOperations(WebUiOptions options)
{
    private readonly Workspace _workspace = options.Workspace;

    private ClaudeSignIns Store => new(new WorkspaceSettings(_workspace));

    private ClaudeSignInRotation Rotation => new(_workspace);

    /// <summary>Every sign-in in use, with its state and last use. With none added, the one default sign-in.</summary>
    public IReadOnlyList<SignInView> List()
    {
        var rotation = Rotation;
        var folders = new ClaudeSignInFolders(_workspace);
        var marks = Marks(rotation);
        var last = rotation.LastUse();
        var usage = rotation.UsageStates();
        var limit = rotation.UsageLimitPercent;
        return [.. rotation.List().Select(s => View(s, marks, last, folders, usage, limit))];
    }

    /// <summary>
    /// Creates a new config folder inside the sign-ins root, adds the sign-in and opens the login in that folder. The other
    /// sign-ins are not touched: the default one stays in the rotation, and the new one stays out of it until it is signed in.
    /// </summary>
    public SignInAdded Add(string? name)
    {
        var store = Store;
        var folders = new ClaudeSignInFolders(_workspace);
        var wanted = string.IsNullOrWhiteSpace(name)
            ? ClaudeSignInFolders.NextName(store.List().Select(s => s.Name))
            : name.Trim();
        var added = store.AddKeepingDefault(wanted, folders.FolderFor(wanted));
        Directory.CreateDirectory(added.ConfigFolder!);
        var rotation = Rotation;
        rotation.MarkLost(added.Name, "Not signed in yet: finish the sign-in, then press Check.");
        var login = options.ClaudeAccount?.StartLogin(added.ConfigFolder)
            ?? new ClaudeLoginStart(false, "claude auth login", ClaudeAccountView.NotAvailable.Problem);
        return new SignInAdded(Row(added.Name), login);
    }

    /// <summary>The usage limit in percent: at or above it a sign-in gets no new run while another has room (ADR 0331).</summary>
    public UsageLimitView UsageLimit() => new(Rotation.UsageLimitPercent, ClaudeSignInRotation.DefaultUsageLimitPercent);

    /// <summary>Sets the usage limit, 1 to 100 percent. Throws <see cref="ArgumentException"/> for any other value.</summary>
    public UsageLimitView SetUsageLimit(int? percent)
    {
        if (percent is not (>= 1 and <= 100))
        {
            throw new ArgumentException("The usage limit is a whole number from 1 to 100 percent.");
        }

        new WorkspaceSettings(_workspace).Set(ClaudeSignInRotation.UsageLimitSetting, percent.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return UsageLimit();
    }

    /// <summary>Opens the login again for one sign-in, in its own folder.</summary>
    public ClaudeLoginStart Login(string name)
    {
        var signIn = Find(name);
        return options.ClaudeAccount?.StartLogin(signIn.ConfigFolder)
            ?? new ClaudeLoginStart(false, "claude auth login", ClaudeAccountView.NotAvailable.Problem);
    }

    /// <summary>A real Claude call in the sign-in's folder: one that works puts it back in the rotation, not signed in or an ended plan takes it out.</summary>
    public async Task<SignInChecked> CheckAsync(string name, CancellationToken ct)
    {
        var signIn = Find(name);
        var account = options.ClaudeAccount is { } reader
            ? await reader.StatusAsync(ct, signIn.ConfigFolder).ConfigureAwait(false)
            : ClaudeAccountView.NotAvailable;
        var rotation = Rotation;
        if (account.LoggedIn)
        {
            rotation.ClearLostLogin(signIn.Name);
        }
        else if (account.PlanEnded)
        {
            rotation.MarkPlanEnded(signIn.Name);
        }
        else
        {
            rotation.MarkLost(signIn.Name, account.Problem ?? "Not signed in.");
        }

        return new SignInChecked(Row(signIn.Name), account);
    }

    /// <summary>
    /// Removes a sign-in from the list. Its folder is deleted only when Autopilot made it inside the sign-ins root; the
    /// default sign-in and a folder given by hand are never deleted (the default one cannot be removed at all).
    /// </summary>
    public SignInRemoved Remove(string name)
    {
        var signIn = Find(name);
        if (signIn.ConfigFolder is null)
        {
            throw new ArgumentException("The default sign-in cannot be removed: it is the Claude Code login of this computer.");
        }

        Store.Remove(signIn.Name);
        Rotation.MarkWorking(signIn.Name);
        var deleted = new ClaudeSignInFolders(_workspace).TryDelete(signIn.ConfigFolder);
        return new SignInRemoved(signIn.Name, deleted);
    }

    private ClaudeSignIn Find(string name) =>
        Rotation.List().FirstOrDefault(s => s.Name == name) ?? throw new ArgumentException($"There is no sign-in named \"{name}\".");

    // An ended plan stays named after its time, until a run or a check on the sign-in works.
    private static Dictionary<string, ClaudeSignInRotation.OutMark> Marks(ClaudeSignInRotation rotation) =>
        rotation.Out().Values.Concat(rotation.PlansEnded().Values).DistinctBy(m => m.Name).ToDictionary(m => m.Name, StringComparer.Ordinal);

    private SignInView Row(string name)
    {
        var rotation = Rotation;
        return View(Find(name), Marks(rotation), rotation.LastUse(), new ClaudeSignInFolders(_workspace), rotation.UsageStates(), rotation.UsageLimitPercent);
    }

    private static SignInView View(
        ClaudeSignIn signIn, IReadOnlyDictionary<string, ClaudeSignInRotation.OutMark> marks, IReadOnlyDictionary<string, DateTimeOffset> last, ClaudeSignInFolders folders,
        IReadOnlyDictionary<string, ClaudeSignInRotation.UsageState> usage, int limit)
    {
        marks.TryGetValue(signIn.Name, out var mark);
        SignInUsageView? shown = usage.TryGetValue(signIn.Name, out var u) && u is { Current: true, Row: { ReadAt: { } readAt } row }
            ? new SignInUsageView(row.Reading.SessionPercent, row.Reading.SessionResetsAt, row.Reading.WeekPercent, row.Reading.WeekResetsAt, readAt, u.Blocked, limit)
            : null;
        var state = mark is null ? "ready" : mark.LostLogin ? "signed-out" : mark.PlanEnded ? "plan-ended" : "limit";
        return new SignInView(signIn.Name, signIn.ConfigFolder is null, signIn.ConfigFolder, state, mark?.Until, mark?.Reason,
            last.TryGetValue(signIn.Name, out var at) ? at : null, signIn.ConfigFolder is not null,
            signIn.ConfigFolder is not null && folders.IsOwned(signIn.ConfigFolder), shown);
    }
}

/// <summary>The usage limit of the sign-ins in percent, and its default.</summary>
public sealed record UsageLimitView(int Percent, int DefaultPercent);

/// <summary>The body of "set the usage limit".</summary>
public sealed record UsageLimitBody(int? Percent);

/// <summary>The optional body of "Add a sign-in": a name; without one the next free <c>account-N</c> is used.</summary>
public sealed record AddSignInBody(string? Name);
