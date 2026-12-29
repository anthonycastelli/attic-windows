using Attic.Core.Api;

namespace Attic.Core.Activity;

public enum ActivityKind { Uploaded, Downloaded, Conflict, LinkCopied, Created, Renamed, Moved, Deleted }

public sealed record ActivityEntry(ActivityKind Kind, string Name, DateTimeOffset At)
{
    public string Label => Kind switch
    {
        ActivityKind.Uploaded => "Uploaded",
        ActivityKind.Downloaded => "Downloaded",
        ActivityKind.Conflict => "Kept both versions",
        ActivityKind.LinkCopied => "Link copied",
        ActivityKind.Created => "Created",
        ActivityKind.Renamed => "Renamed",
        ActivityKind.Moved => "Moved",
        _ => "Moved to Trash",
    };
}

/// <summary>What this PC did lately, newest first, kept between launches.</summary>
public sealed class ActivityLog(Settings settings)
{
    private const int Limit = 30;
    private readonly Lock gate = new();

    public event Action? Changed;

    public IReadOnlyList<ActivityEntry> Entries => settings.Get<List<ActivityEntry>>("activity") ?? [];

    public void Record(ActivityKind kind, string name)
    {
        lock (gate) settings.Set("activity", Entries.Prepend(new ActivityEntry(kind, name, DateTimeOffset.Now)).Take(Limit).ToList());
        Changed?.Invoke();
    }

    public void Clear() => settings.Set<List<ActivityEntry>>("activity", null);
}

public enum TransferDirection { Upload, Download }

public sealed class Transfer(TransferMonitor monitor, TransferDirection direction, string name, long total) : IDisposable, IProgress<long>
{
    public TransferDirection Direction { get; } = direction;
    public string Name { get; } = name;
    public long Total { get; } = total;
    public long Completed { get; private set; }
    public double Fraction => Total > 0 ? Math.Min(1, (double)Completed / Total) : 0;

    public void Report(long value) => Completed = value;
    public void Dispose() => monitor.End(this);
}

/// <summary>The files moving now. The tray window reads it once a second while it's open.</summary>
public sealed class TransferMonitor
{
    private readonly Lock gate = new();
    private readonly List<Transfer> active = [];

    public Transfer Begin(TransferDirection direction, string name, long total)
    {
        var transfer = new Transfer(this, direction, name, total);
        lock (gate) active.Add(transfer);
        return transfer;
    }

    internal void End(Transfer transfer)
    {
        lock (gate) active.Remove(transfer);
    }

    /// <summary>Largest first: they stay longest, so the rows shown don't flicker.</summary>
    public IReadOnlyList<Transfer> Active
    {
        get { lock (gate) return [.. active.OrderByDescending(transfer => transfer.Total)]; }
    }
}

/// <summary>What to announce from a look at Activity on the server, given what the last look saw.</summary>
public sealed record ActivityDigest(IReadOnlyList<NotificationDTO> Fresh, Dictionary<Guid, int> Seen, IReadOnlyList<Guid> Read)
{
    /// <summary>With no earlier look nothing is fresh: signing in shouldn't bring a flood of old news.
    /// A notification that covers more than last time ("added 3 files" became 5) is fresh again.</summary>
    public static ActivityDigest From(NotificationsPage page, Dictionary<Guid, int>? stored)
    {
        var unread = page.Notifications.Where(note => note.ReadAt is null).ToList();
        return new ActivityDigest(
            stored is null ? [] : [.. unread.Where(note => stored.GetValueOrDefault(note.ID) < note.Count)],
            unread.ToDictionary(note => note.ID, note => note.Count),
            [.. page.Notifications.Where(note => note.ReadAt is not null).Select(note => note.ID)]);
    }
}

/// <summary>The kinds of notification Attic posts, each with its own switch in Settings.</summary>
public sealed record NotificationType(string Key, string Title, string? Kind, bool PlaysSound)
{
    public static readonly NotificationType Comments = new("comments", "Comments on your files", NotificationKind.Comment, false);
    public static readonly NotificationType Mentions = new("mentions", "Mentions", NotificationKind.Mention, true);
    public static readonly NotificationType AddedFiles = new("addedFiles", "Files added to shared folders", NotificationKind.Added, false);
    public static readonly NotificationType FileRequests = new("fileRequests", "Files sent to your requests", NotificationKind.FileRequest, true);
    public static readonly NotificationType LinkCopied = new("linkCopied", "Copied links", null, false);
    public static readonly NotificationType Updates = new("updates", "Attic updates", null, false);

    public static readonly NotificationType[] All = [Comments, Mentions, AddedFiles, FileRequests, LinkCopied, Updates];

    public bool IsOn(Settings settings) => settings.Get<bool?>("notifications." + Key) ?? true;
    public void SetOn(Settings settings, bool on) => settings.Set<bool?>("notifications." + Key, on);

    /// <summary>A kind a newer server added has no switch, so it follows the rest of Activity.</summary>
    public static bool Shows(string kind, Settings settings) =>
        All.FirstOrDefault(type => type.Kind == kind)?.IsOn(settings) ?? All.Any(type => type.Kind is not null && type.IsOn(settings));

    public static bool Sounds(IEnumerable<string> kinds, Settings settings) =>
        (settings.Get<bool?>("notifications.sound") ?? true) && kinds.Any(kind => All.Any(type => type.Kind == kind && type.PlaysSound));
}
