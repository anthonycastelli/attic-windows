using System.Diagnostics;
using Attic.CloudFiles;
using Attic.Core;
using Attic.Core.Activity;
using Attic.Core.Client;
using Attic.Core.Sync;
using CommunityToolkit.Mvvm.ComponentModel;
using Windows.Storage;

namespace Attic.App;

/// <summary>What the app knows: whether it's signed in, which address it's using, and how sync
/// is going. One per process. Properties change on the UI thread.</summary>
public sealed partial class AppModel : ObservableObject, ISyncObserver
{
    private readonly string data = ApplicationData.Current.LocalFolder.Path;
    private readonly Dictionary<string, string> issues = new(StringComparer.OrdinalIgnoreCase);
    private ItemDatabase? database;
    private SyncRoot? root;
    private FolderWatcher? watcher;
    private SyncRunner? runner;

    public AppModel()
    {
        Log.Open(data);
        Settings = new Settings(data);
        Activity = new ActivityLog(Settings);
        Store = new AccountStore(data, new DpapiVault(data));
        Notices = new Notices(this);
    }

    public Settings Settings { get; }
    public ActivityLog Activity { get; }
    public TransferMonitor Transfers { get; } = new();
    public AccountStore Store { get; }
    public Notices Notices { get; }
    public AtticClient? Client { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSignedIn), nameof(StatusLine))]
    public partial ServerAccount? Account { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusLine))]
    public partial Route Route { get; private set; } = Route.Offline;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusLine))]
    public partial SyncState State { get; private set; } = SyncState.Starting;

    /// <summary>Why the app went back to sign-in on its own.</summary>
    [ObservableProperty]
    public partial string? SignedOutReason { get; private set; }

    [ObservableProperty]
    public partial AppRelease? AppUpdate { get; set; }

    public bool IsSignedIn => Account is not null;

    public string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Attic");

    public bool IsPaused
    {
        get => Settings.Get<bool>("paused");
        set
        {
            Settings.Set("paused", value);
            if (runner is not null) runner.IsPaused = value;
            OnPropertyChanged();
        }
    }

    /// <summary>What couldn't sync and why, by path.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Issues
    {
        get { lock (issues) return [.. issues]; }
    }

    public string StatusLine => State switch
    {
        _ when Account is null => "Not signed in",
        SyncState.Paused => "Paused",
        SyncState.FolderMissing => "The Attic folder is missing",
        SyncState.NeedsSignIn when Client?.Connection.DifferentServerHost is { } host => $"A different server is answering at {host}",
        SyncState.NeedsSignIn => "Sign in again",
        SyncState.Offline => "Can't reach your server",
        SyncState.Starting => "Starting…",
        SyncState.Syncing => $"Syncing · {Route.Label}",
        _ => $"Up to date · {Route.Label}",
    };

    // MARK: Signing in and out

    public async Task StartAsync()
    {
        if (AtticClient.Restore(Store) is { } client) await BeginAsync(client);
    }

    public Task SignedInAsync(AtticClient client) => BeginAsync(client);

    private async Task BeginAsync(AtticClient client)
    {
        Client = client;
        Account = client.Account;
        SignedOutReason = null;
        client.Connection.RouteChanged += route => App.Dispatcher.TryEnqueue(() =>
        {
            Route = route;
            Account = client.Account;
            if (route.Kind != RouteKind.Offline) runner?.PullSoon();
        });
        try
        {
            await StartSyncAsync(client);
        }
        catch (Exception error)
        {
            // Explorer refused the folder: say so, and leave the rest of the app working.
            Log.Error("Couldn't start sync", error);
            State = SyncState.FolderMissing;
        }
        Notices.Start(client);
        await RefreshAccountAsync();
    }

    private async Task StartSyncAsync(AtticClient client)
    {
        var account = client.Account;
        if (account.User.RootItemID is not { } rootID) throw new InvalidOperationException("The account has no folder.");
        await SyncRoot.RegisterAsync(Folder, account, Path.Combine(AppContext.BaseDirectory, "Assets", "Attic.ico") + ",0");

        database = new ItemDatabase(Path.Combine(data, "items.db"));
        // Another account's or server's items are never compared with this one's.
        var owner = $"{account.ServerID}/{account.User.ID}";
        if (database.State("owner") != owner)
        {
            database.Clear();
            database.SetState("owner", owner);
        }
        var tree = new LocalTree(Folder);
        root = new SyncRoot(tree, client, database, Transfers, Activity);
        root.Connect();
        runner = new SyncRunner(new SyncEngine(client, tree, database, rootID, Environment.MachineName, this), client, database) { IsPaused = IsPaused };
        root.OutOfDate += runner.PullSoon;
        runner.StateChanged += state => App.Dispatcher.TryEnqueue(() => State = state);
        runner.RemoteChanged += Notices.CheckSoon;
        runner.SignInNeeded += error => App.Dispatcher.TryEnqueue(() =>
        {
            if (error.Failure == AtticFailure.NotSignedIn)
                _ = EndAsync("This device was signed out of Attic. Sign in again to keep your files in sync.");
        });
        watcher = new FolderWatcher(tree, runner);
        runner.Start();
    }

    public async Task StopAsync()
    {
        Notices.Stop();
        watcher?.Dispose();
        if (runner is not null) await runner.DisposeAsync();
        root?.Dispose();
        database?.Dispose();
        (watcher, runner, root, database) = (null, null, null, null);
    }

    public async Task SignOutAsync()
    {
        var client = Client;
        await StopAsync();
        if (client is not null) await client.SignOutAsync();
        await EndAsync(null);
    }

    /// <summary>For when another server has taken this one's address.</summary>
    public Task SignInAgainAsync() =>
        EndAsync($"A different Attic server is answering at {Client?.Connection.DifferentServerHost}. Sign in to it to continue.");

    private async Task EndAsync(string? reason)
    {
        await StopAsync();
        if (Account is { } account)
        {
            SyncRoot.Unregister(account.User.ID);
            SetFolderAside();
        }
        Client?.Forget();
        Client?.Dispose();
        Client = null;
        foreach (var file in Directory.GetFiles(data, "items.db*")) File.Delete(file);
        Activity.Clear();
        Settings.Set<Dictionary<Guid, int>>("seenActivity", null);
        lock (issues) issues.Clear();
        Account = null;
        Route = Route.Offline;
        State = SyncState.Starting;
        SignedOutReason = reason;
        if (reason is not null) App.Current.ShowWelcome();
    }

    /// <summary>Keeps what's left in the folder, such as files that hadn't uploaded yet, away from
    /// whoever signs in next: it would upload to their Attic.</summary>
    private void SetFolderAside()
    {
        try
        {
            if (!Directory.Exists(Folder)) return;
            if (!Directory.EnumerateFiles(Folder, "*", SearchOption.AllDirectories).Any())
            {
                Directory.Delete(Folder, recursive: true);
                return;
            }
            var aside = $"{Folder} (signed out {DateTime.Now:yyyy-MM-dd HH.mm.ss})";
            Directory.Move(Folder, aside);
            Open(aside);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Error("Couldn't set the folder aside", error);
        }
    }

    public async Task RefreshAccountAsync()
    {
        if (Client is not { } client) return;
        try
        {
            await client.ServerInfoAsync();
            await client.MeAsync();
            Route = await client.Connection.CurrentRouteAsync();
        }
        catch (AtticException) { /* The sync loop reports it. */ }
        if (Client == client) Account = client.Account;
    }

    // MARK: Opening things

    public void OpenFolder() => Open(Folder);

    public void OpenWeb(string page)
    {
        if (Account?.WebURL is { } web) Open(web.At(page).AbsoluteUri);
    }

    public static void Open(string target) => Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose();

    // MARK: ISyncObserver, on background threads

    void ISyncObserver.Record(ActivityKind kind, string name) => Activity.Record(kind, name);

    IProgress<long> ISyncObserver.BeginUpload(string name, long size, out IDisposable transfer)
    {
        var begun = Transfers.Begin(TransferDirection.Upload, name, size);
        transfer = begun;
        return begun;
    }

    void ISyncObserver.SetIssue(string path, string? message)
    {
        lock (issues)
        {
            if (message is null) issues.Remove(path);
            else issues[path] = message;
        }
    }

    Task<bool> ISyncObserver.ConfirmDeletionAsync(DeletionRequest request, CancellationToken cancel)
    {
        if (request.SharedFolders.Count == 0)
        {
            return Question.AskAsync($"Delete {request.ItemCount:N0} items from Attic?",
                $"{request.ItemCount:N0} files and folders were deleted from the Attic folder on this PC. Deleting them moves them to Trash on your server, for all your devices.\n\nChoose No to put them back.").WaitAsync(cancel);
        }
        return Question.AskAsync("Delete a shared folder?",
            $"Deleting “{string.Join("”, “", request.SharedFolders)}” leaves the shared folder. If you own it, it stops being shared and moves to Trash for everyone.\n\nChoose No to put it back.").WaitAsync(cancel);
    }
}
