using Attic.Core.Api;
using Attic.Core.Client;

namespace Attic.Core.Sync;

public enum SyncState
{
    Starting,
    Syncing,
    UpToDate,
    Paused,
    Offline,
    /// <summary>The Attic folder is missing.</summary>
    FolderMissing,
    NeedsSignIn,
}

/// <summary>Runs the engine: pulls when the server has something new, pushes when files here
/// change, one at a time, and tries again after a failure.</summary>
public sealed class SyncRunner(SyncEngine engine, AtticClient client, ItemDatabase database) : IAsyncDisposable
{
    /// <summary>How long a folder must be quiet before its changes go: an app's save is several
    /// steps, and a move is a deletion followed by a creation.</summary>
    private static readonly TimeSpan Quiet = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxQuietWait = TimeSpan.FromSeconds(10);
    /// <summary>Catches anything the watcher missed.</summary>
    private static readonly TimeSpan FullLookInterval = TimeSpan.FromHours(1);

    private static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan LastRetry = TimeSpan.FromMinutes(5);

    private readonly CancellationTokenSource stopping = new();
    private readonly SemaphoreSlim wake = new(0, 1);
    private readonly Lock gate = new();
    private readonly HashSet<string> dirty = new(StringComparer.OrdinalIgnoreCase);
    private DateTime firstDirtyAt;
    private DateTime lastDirtyAt;
    private bool everythingDirty = true;
    private bool remoteChanged = true;
    private bool paused;
    private bool pullPlanned;
    private TimeSpan retryDelay = FirstRetry;
    private Task? work;
    private Task? listening;

    public SyncState State { get; private set; } = SyncState.Starting;

    /// <summary>Raised on a background thread.</summary>
    public event Action<SyncState>? StateChanged;
    /// <summary>The server had something new; also a good moment to look at Activity.</summary>
    public event Action? RemoteChanged;
    /// <summary>Only signing in again fixes this. Sync has stopped.</summary>
    public event Action<AtticException>? SignInNeeded;

    public void Start()
    {
        work = Task.Run(() => WorkAsync(stopping.Token));
        listening = Task.Run(() => ListenAsync(stopping.Token));
    }

    /// <summary>Something changed at these paths, relative to the Attic folder.</summary>
    public void Changed(params IEnumerable<string> paths)
    {
        lock (gate)
        {
            var now = DateTime.UtcNow;
            if (dirty.Count == 0) firstDirtyAt = now;
            lastDirtyAt = now;
            dirty.UnionWith(paths);
        }
        Wake();
    }

    /// <summary>The watcher lost track: compare everything.</summary>
    public void LostTrack()
    {
        lock (gate) everythingDirty = true;
        Wake();
    }

    public void PullSoon()
    {
        lock (gate) remoteChanged = true;
        Wake();
    }

    public bool IsPaused
    {
        get { lock (gate) return paused; }
        set
        {
            lock (gate)
            {
                paused = value;
                if (!value) remoteChanged = true;
            }
            Wake();
        }
    }

    private void Wake()
    {
        try { wake.Release(); }
        catch (SemaphoreFullException) { }
    }

    private void Set(SyncState state)
    {
        if (State == state) return;
        State = state;
        StateChanged?.Invoke(state);
    }

    private async Task WorkAsync(CancellationToken cancel)
    {
        var backoff = TimeSpan.FromSeconds(2);
        var lastFullLook = DateTime.MinValue;
        while (!cancel.IsCancellationRequested)
        {
            List<string> paths = [];
            var everything = false;
            var pull = false;
            try
            {
                var wait = NextWait();
                if (wait != TimeSpan.Zero)
                {
                    if (IsPaused) Set(SyncState.Paused);
                    await wake.WaitAsync(wait, cancel);
                    if (DateTime.UtcNow - lastFullLook > FullLookInterval) lock (gate) everythingDirty = true;
                    continue;
                }
                lock (gate)
                {
                    (everything, pull) = (everythingDirty, remoteChanged);
                    paths.AddRange(dirty);
                    (everythingDirty, remoteChanged) = (false, false);
                    dirty.Clear();
                }

                Set(SyncState.Syncing);
                // The server's changes first, so a push knows about them. Always, then: it's one
                // quick request when there's nothing new.
                await engine.PullAsync(cancel);
                pull = false;
                var again = everything ? await engine.PushEverythingAsync(cancel) : await engine.PushAsync(paths, cancel);
                if (everything) lastFullLook = DateTime.UtcNow;
                if (again.Count > 0) RetryLater(again, cancel);
                else retryDelay = FirstRetry;
                if (database.WaitingForRefresh().Count > 0) RetryPullLater(cancel);
                backoff = TimeSpan.FromSeconds(2);
                Set(SyncState.UpToDate);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error)
            {
                lock (gate)
                {
                    everythingDirty |= everything;
                    remoteChanged |= pull;
                    if (paths.Count > 0)
                    {
                        if (dirty.Count == 0) firstDirtyAt = lastDirtyAt = DateTime.UtcNow;
                        dirty.UnionWith(paths);
                    }
                }
                if (error is AtticException { NeedsSignIn: true } refused)
                {
                    Set(SyncState.NeedsSignIn);
                    SignInNeeded?.Invoke(refused);
                    // Another server at this address may only be another network: keep trying.
                    if (refused.Failure == AtticFailure.NotSignedIn) return;
                }
                else
                {
                    Set(error is SyncRootMissingException ? SyncState.FolderMissing : SyncState.Offline);
                    if (error is not (AtticException or SyncRootMissingException)) Log.Error("Sync stopped early", error);
                }
                try { await Task.Delay(backoff, cancel); }
                catch (OperationCanceledException) { return; }
                backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 60));
            }
        }
    }

    /// <summary>Zero when there's work to do now.</summary>
    private TimeSpan NextWait()
    {
        lock (gate)
        {
            if (paused) return Timeout.InfiniteTimeSpan;
            if (everythingDirty) return TimeSpan.Zero;
            if (dirty.Count > 0)
            {
                var now = DateTime.UtcNow;
                var ready = lastDirtyAt + Quiet;
                var latest = firstDirtyAt + MaxQuietWait;
                var at = ready < latest ? ready : latest;
                return at <= now ? TimeSpan.Zero : at - now;
            }
            return remoteChanged ? TimeSpan.Zero : FullLookInterval;
        }
    }

    private async void RetryLater(IReadOnlyList<string> paths, CancellationToken cancel)
    {
        var delay = retryDelay;
        // Slower each time, so a big file the server keeps refusing isn't sent over and over.
        retryDelay = delay * 2 < LastRetry ? delay * 2 : LastRetry;
        try
        {
            await Task.Delay(delay, cancel);
            Changed(paths);
        }
        catch (OperationCanceledException) { }
    }

    private async void RetryPullLater(CancellationToken cancel)
    {
        // One at a time: each pull that leaves something waiting plans the next.
        lock (gate)
        {
            if (pullPlanned) return;
            pullPlanned = true;
        }
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(15), cancel);
            lock (gate) pullPlanned = false;
            PullSoon();
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Long-polls the server, so an edit made elsewhere shows up in a second or two.</summary>
    private async Task ListenAsync(CancellationToken cancel)
    {
        long? anchor = null;
        var backoff = TimeSpan.FromSeconds(2);
        while (!cancel.IsCancellationRequested)
        {
            try
            {
                if (anchor is null)
                {
                    anchor = await client.CurrentAnchorAsync(cancel);
                    // Something may have changed between the first pull and this.
                    PullSoon();
                }
                var result = await client.WaitForChangesAsync(anchor.Value, cancel);
                anchor = result.Anchor;
                if (result.Changed)
                {
                    PullSoon();
                    RemoteChanged?.Invoke();
                }
                backoff = TimeSpan.FromSeconds(2);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                // The worker reports a lost sign-in; it asks the server too.
                if (error is AtticException { Failure: AtticFailure.NotSignedIn })
                {
                    PullSoon();
                    return;
                }
                try { await Task.Delay(backoff, cancel); }
                catch (OperationCanceledException) { return; }
                backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 60));
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await stopping.CancelAsync();
        foreach (var task in new[] { work, listening })
        {
            if (task is not null) await task;
        }
    }
}
