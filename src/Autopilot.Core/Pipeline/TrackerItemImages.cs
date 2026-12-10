using System.Text.RegularExpressions;
using Autopilot.Core.Pool;
using Autopilot.Core.Tasks;

namespace Autopilot.Core.Pipeline;

/// <summary>
/// Saves the images of a tracker item's description as files, so agents can open them. The tracker's module decides which
/// addresses it reads (its own host only) and holds the credential; this class sees only the bytes.
/// </summary>
public static partial class TrackerItemImages
{
    /// <summary>The folder inside a run folder that holds the images.</summary>
    public const string FolderName = "images";

    /// <summary>Most images read for one item; the rest are named as not read.</summary>
    public const int MaxImages = 20;

    [GeneratedRegex(@"!\[[^\]]*\]\((https?://[^\s)`]+)\)")]
    private static partial Regex ImageRegex();

    /// <summary>
    /// The item with <see cref="WorkItem.Images"/> and <see cref="WorkItem.UnreadImages"/> filled from the images of its
    /// body. A source that has no tracker images (local tasks) leaves the item as it is. Nothing here fails the caller.
    /// </summary>
    public static async Task<WorkItem> FillAsync(WorkItem item, IWorkItemSource source, string folder, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (TrackerOf(source) is not { } tracker)
        {
            return item;
        }

        var addresses = ImageRegex().Matches(item.Body ?? string.Empty).Select(m => m.Groups[1].Value).Distinct(StringComparer.Ordinal).ToList();
        if (addresses.Count == 0)
        {
            return item;
        }

        var files = new TaskAttachments(folder);
        var read = new List<WorkItemImage>();
        var unread = new List<string>();
        foreach (var address in addresses)
        {
            string? name = null;
            if (read.Count < MaxImages)
            {
                try
                {
                    if (await tracker.ReadImageAsync(address, ct).ConfigureAwait(false) is { } image)
                    {
                        name = files.Save(image.Content);
                    }
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    // A timeout, a lost sign-in or a full disk: the prompt names the image as not read.
                }
            }

            if (name is null)
            {
                unread.Add(address);
            }
            else
            {
                read.Add(new WorkItemImage(name, Path.Combine(files.Folder, name)) { Address = address });
            }
        }

        return item with { Images = read, UnreadImages = unread.Count == 0 ? null : unread };
    }

    private static ITrackerImages? TrackerOf(IWorkItemSource source) => source switch
    {
        ITrackerImages tracker => tracker,
        PoolNotesWorkItemSource notes => TrackerOf(notes.Inner),
        _ => null,
    };
}
