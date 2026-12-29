using System.Collections.Concurrent;
using Attic.Core.Activity;
using Attic.Core.Api;
using Attic.Core.Client;

namespace Attic.Core.Sync;

/// <summary>The Attic folder is missing: someone moved it, or its drive isn't connected.</summary>
public sealed class SyncRootMissingException() : IOException("The Attic folder isn't where it was.");

/// <summary>Decides what to change on each side. Not safe to run twice at once: SyncRunner calls
/// one method at a time.
///
/// Every write carries the version this PC last saw. When the server has moved on, an edit is
/// kept as a "conflicted copy" beside the original, so nobody's work is lost, and a rename or
/// move is applied on top of the newer version. Nothing here depends on where a change came
/// from: each step compares the disk, the database and the server, so seeing our own change
/// again does nothing.</summary>
public sealed class SyncEngine(IRemoteStore remote, ILocalTree local, ItemDatabase database, Guid rootID, string deviceName, ISyncObserver observer)
{
    private const int ParallelUploads = 4;
    /// <summary>Deleting more than this many items at once asks first.</summary>
    public const int LargeDeletion = 500;

    // MARK: Server to PC

    /// <summary>Applies everything new on the server. Lists it all the first time, and again when
    /// the server no longer has the changes since the last look.</summary>
    public async Task PullAsync(CancellationToken cancel)
    {
        if (!local.RootExists) throw new SyncRootMissingException();
        foreach (var id in database.WaitingForRefresh()) await RefreshAsync(id, cancel);

        if (database.Anchor is not { } anchor)
        {
            await ListEverythingAsync(cancel);
            return;
        }
        try
        {
            while (true)
            {
                var changes = await remote.ChangesAsync(anchor, cancel);
                foreach (var id in changes.DeletedIDs) ApplyDeletion(id);
                await ApplyAllAsync(changes.Items, listNewFolders: true, cancel);
                anchor = changes.Anchor;
                database.Anchor = anchor;
                if (!changes.HasMore) return;
            }
        }
        catch (AtticException error) when (error.Code == ApiErrorCode.AnchorExpired)
        {
            await ListEverythingAsync(cancel);
        }
    }

    private async Task ListEverythingAsync(CancellationToken cancel)
    {
        // Taken first, so a change made while listing is seen again afterwards.
        var anchor = await remote.CurrentAnchorAsync(cancel);
        var root = await remote.ItemAsync(rootID, cancel);
        database.Save(ItemRecord.From(root, "") with { ParentID = null });

        var seen = new HashSet<Guid> { rootID };
        try
        {
            // The index comes in ID order, so a child can arrive before its folder: apply it whole.
            var items = new List<ItemDTO>();
            string? cursor = null;
            do
            {
                var page = await remote.IndexAsync(cursor, cancel);
                items.AddRange(page.Items);
                cursor = page.NextCursor;
            } while (cursor is not null);
            seen.UnionWith(items.Select(item => item.ID));
            await ApplyAllAsync(items, listNewFolders: false, cancel);
        }
        catch (AtticException error) when (error.Status == 404)
        {
            // A server without the index: walk the folders.
            var folders = new Queue<Guid>([rootID]);
            while (folders.TryDequeue(out var folder))
            {
                var children = new List<ItemDTO>();
                await foreach (var item in remote.AllChildrenAsync(folder, cancel)) children.Add(item);
                await ApplyAllAsync(children, listNewFolders: false, cancel);
                foreach (var item in children)
                {
                    seen.Add(item.ID);
                    if (item.Kind == ItemKind.Folder) folders.Enqueue(item.ID);
                }
            }
        }
        foreach (var id in database.AllIDs())
        {
            if (!seen.Contains(id)) ApplyDeletion(id);
        }
        database.Anchor = anchor;
    }

    /// <summary>Applies items, folders before what's in them.</summary>
    private async Task ApplyAllAsync(IEnumerable<ItemDTO> items, bool listNewFolders, CancellationToken cancel)
    {
        var waiting = items.GroupBy(item => item.ID).ToDictionary(group => group.Key, group => group.Last());
        var newFolders = new Queue<Guid>();

        async Task Visit(ItemDTO item)
        {
            if (!waiting.Remove(item.ID)) return;
            if (item.ParentID is { } parent && item.ID != rootID)
            {
                if (waiting.TryGetValue(parent, out var above)) await Visit(above);
                else if (database.Get(parent) is null && !await FetchFolderAsync(parent, cancel)) return;
            }
            var isNew = database.Get(item.ID) is null;
            ApplyOrPostpone(item);
            if (isNew && item.Kind == ItemKind.Folder) newFolders.Enqueue(item.ID);
        }

        while (waiting.Count > 0)
        {
            cancel.ThrowIfCancellationRequested();
            await Visit(waiting.Values.First());
        }
        if (!listNewFolders) return;
        // A folder just shared or restored brings only itself: what's in it isn't in the feed.
        while (newFolders.TryDequeue(out var folder))
        {
            if (database.Get(folder) is null) continue;
            await foreach (var item in remote.AllChildrenAsync(folder, cancel))
            {
                if (database.Get(item.ID) is not null) continue;
                ApplyOrPostpone(item);
                if (item.Kind == ItemKind.Folder) newFolders.Enqueue(item.ID);
            }
        }
    }

    /// <summary>Brings in a folder an item is in, and those above it.</summary>
    private async Task<bool> FetchFolderAsync(Guid id, CancellationToken cancel)
    {
        ItemDTO folder;
        try { folder = await remote.ItemAsync(id, cancel); }
        catch (AtticException error) when (error.Code == ApiErrorCode.NotFound) { return false; }
        if (folder.ParentID is { } parent && database.Get(parent) is null && !await FetchFolderAsync(parent, cancel)) return false;
        ApplyOrPostpone(folder);
        return database.Get(id) is not null;
    }

    private async Task RefreshAsync(Guid id, CancellationToken cancel)
    {
        try
        {
            var item = await remote.ItemAsync(id, cancel);
            database.DoneRefreshing(id);
            ApplyOrPostpone(item);
        }
        catch (AtticException error) when (error.Code == ApiErrorCode.NotFound)
        {
            database.DoneRefreshing(id);
            ApplyDeletion(id);
        }
    }

    private void ApplyOrPostpone(ItemDTO item)
    {
        try
        {
            Apply(item);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // An app has the file open. The database still says the old version; try again next time.
            database.MarkForRefresh(item.ID);
        }
    }

    private void Apply(ItemDTO item)
    {
        if (item.ID == rootID)
        {
            database.Save(ItemRecord.From(item, "") with { ParentID = null });
            return;
        }
        // Links point at paths on one computer; they'd be broken here.
        if (item.Kind == ItemKind.Symlink || ItemNames.IsIgnored(item.Name)) return;
        if (item.ParentID is not { } parentID || database.PathOf(parentID) is not { } parent) return;

        var known = database.Get(item.ID);
        var localName = known is not null && known.Name == item.Name && known.ParentID == parentID
            ? known.LocalName
            : ItemNames.Unique(ItemNames.ToLocal(item.Name), name => database.Child(parentID, name) is { } other && other.ID != item.ID);
        var path = RelativePath.Join(parent, localName);

        if (known is null) Add(item, path);
        else Update(item, known, path, localName);
    }

    private void Add(ItemDTO item, string path)
    {
        var existing = local.Find(path);
        if (existing is null)
        {
            local.CreatePlaceholder(path, item);
        }
        else if (existing.ItemID != item.ID || item.Kind == ItemKind.File)
        {
            // Even this very item's file may hold an older version: the database was lost, and with
            // it which version this is. Only the content can tell.
            var isOurs = existing.ItemID == item.ID;
            if (existing.IsFolder && item.Kind == ItemKind.Folder) local.Adopt(path, item, null);
            else if ((isOurs || existing.ItemID is null) && existing.IsHydrated && HasContent(existing, item)) local.Adopt(path, item, null);
            else if (isOurs && (existing.IsInSync || !existing.IsHydrated)) local.SetRemoteContent(path, item);
            else
            {
                // Something else is in the way, or an edit: keep it under another name, to upload as its own file.
                if (isOurs) local.Detach(existing.Path);
                local.Move(existing.Path, FreePath(path));
                local.CreatePlaceholder(path, item);
            }
        }
        database.Save(ItemRecord.From(item, RelativePath.Name(path)));
    }

    private void Update(ItemDTO item, ItemRecord known, string path, string localName)
    {
        var oldPath = database.PathOf(item.ID);
        if (oldPath is not null && oldPath != path && local.Find(oldPath) is { } entry && entry.ItemID == item.ID)
        {
            if (local.Find(path) is { } inTheWay && inTheWay.ItemID != item.ID) local.Move(inTheWay.Path, FreePath(path));
            local.Move(oldPath, path);
        }

        var next = ItemRecord.From(item, localName);
        if (item.Kind == ItemKind.File && item.ContentVersion != known.ContentVersion)
        {
            var current = local.Find(path);
            if (current is { ItemID: { } id, IsInSync: true } && id == item.ID)
            {
                local.SetRemoteContent(path, item);
            }
            else
            {
                // Edited, replaced or deleted here since: keep the version that change was based
                // on, so sending it finds the conflict.
                next = next with { ContentVersion = known.ContentVersion, ContentHash = known.ContentHash, Size = known.Size };
            }
        }
        database.Save(next);
    }

    private void ApplyDeletion(Guid id)
    {
        if (id == rootID || database.Get(id) is null) return;
        try
        {
            if (database.PathOf(id) is { } path && local.Find(path) is { } entry && entry.ItemID == id) RemoveLocal(entry);
            database.Remove(id);
            database.DoneRefreshing(id);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            database.MarkForRefresh(id);
        }
    }

    /// <summary>Deletes what the server deleted, except edits it never had: those stay, as new
    /// files to upload. Returns whether anything was kept.</summary>
    private bool RemoveLocal(LocalEntry entry)
    {
        var keep = false;
        if (entry.IsFolder)
        {
            foreach (var child in local.Children(entry.Path)) keep |= RemoveLocal(child);
        }
        else
        {
            keep = (entry.ItemID is null && !ItemNames.IsIgnored(entry.Name)) || (!entry.IsInSync && entry.IsHydrated);
        }
        if (!keep) local.Delete(entry.Path);
        else if (entry.ItemID is not null) local.Detach(entry.Path);
        return keep;
    }

    private bool HasContent(LocalEntry entry, ItemDTO item)
    {
        if (entry.IsFolder || item.Kind != ItemKind.File || entry.Size != item.Size || item.ContentHash is null) return false;
        using var file = local.OpenRead(entry.Path);
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(file)) == item.ContentHash;
    }

    private string FreePath(string path)
    {
        var parent = RelativePath.Parent(path);
        var name = ItemNames.Unique(ItemNames.ConflictedCopy(RelativePath.Name(path), deviceName),
            candidate => local.Find(RelativePath.Join(parent, candidate)) is not null);
        return RelativePath.Join(parent, name);
    }

    // MARK: PC to server

    /// <summary>Compares everything on disk with the database: at launch, for what changed while
    /// Attic wasn't running, and after the watcher missed something.</summary>
    public Task<IReadOnlyList<string>> PushEverythingAsync(CancellationToken cancel)
    {
        if (!local.RootExists) throw new SyncRootMissingException();
        var paths = new List<string>();
        var folders = new Queue<string>([""]);
        while (folders.TryDequeue(out var folder))
        {
            foreach (var entry in local.Children(folder))
            {
                paths.Add(entry.Path);
                if (entry.IsFolder && !entry.IsLink) folders.Enqueue(entry.Path);
            }
        }
        foreach (var id in database.AllIDs())
        {
            if (id != rootID && database.PathOf(id) is { } path) paths.Add(path);
        }
        return PushAsync(paths, cancel);
    }

    /// <summary>Sends what changed at these paths. Returns those to try again later: a file
    /// still in use, or one that changed while it was uploading.</summary>
    public async Task<IReadOnlyList<string>> PushAsync(IEnumerable<string> paths, CancellationToken cancel)
    {
        if (!local.RootExists) throw new SyncRootMissingException();
        var batch = new Batch();
        var missing = new List<string>();
        foreach (var path in paths.Where(path => path.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(RelativePath.Depth))
        {
            cancel.ThrowIfCancellationRequested();
            if (RelativePath.AnyPart(path, ItemNames.IsIgnored)) continue;
            // Things that are there first, so a move is seen as one and not as a deletion.
            if (local.Find(path) is not { } entry) missing.Add(path);
            else await TryAsync(entry.Path, batch, () => ReconcileAsync(entry, batch, cancel), cancel);
        }

        await Parallel.ForEachAsync(batch.Uploads.Values, new ParallelOptions { MaxDegreeOfParallelism = ParallelUploads, CancellationToken = cancel },
            async (upload, token) => await TryAsync(upload.Path, batch, () => UploadAsync(upload, batch, token), token));

        await SendDeletionsAsync(missing, batch, cancel);
        return [.. batch.Retry.Keys];
    }

    private sealed class Batch
    {
        public HashSet<Guid> Seen { get; } = [];
        public Dictionary<string, PendingUpload> Uploads { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, bool> Retry { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>A file to send: a new one, or an edit of a known item.</summary>
    private sealed record PendingUpload(string Path, Guid? ItemID);

    /// <summary>Runs one item's work, so a problem with it doesn't stop the rest. Losing the
    /// server or the sign-in does.</summary>
    private async Task TryAsync(string path, Batch batch, Func<Task> work, CancellationToken cancel)
    {
        try
        {
            await work();
            observer.SetIssue(path, null);
        }
        catch (AtticException error) when (error.Failure is AtticFailure.Api or AtticFailure.InvalidResponse && error.Code != ApiErrorCode.NotAuthenticated)
        {
            if (error.IsTemporary) batch.Retry[path] = true;
            else observer.SetIssue(path, error.Message);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            cancel.ThrowIfCancellationRequested();
            // In use, or gone again already; the next look finds out.
            batch.Retry[path] = true;
        }
    }

    private async Task ReconcileAsync(LocalEntry entry, Batch batch, CancellationToken cancel)
    {
        if (entry.IsLink || ItemNames.IsIgnored(entry.Name)) return;
        var known = entry.ItemID is { } id ? database.Get(id) : null;
        if (known is not null && !batch.Seen.Add(known.ID))
        {
            // Two files for one item: an app's old copy, still around after its save. Next look.
            if (database.PathOf(known.ID) is { } place && !place.Equals(entry.Path, StringComparison.OrdinalIgnoreCase)) batch.Retry[entry.Path] = true;
            return;
        }

        if (known is null)
        {
            await SendNewAsync(entry, batch, cancel);
            return;
        }

        if (database.PathOf(known.ID) is { } oldPath && oldPath != entry.Path)
        {
            // Many apps save by moving the old file aside and writing a new one in its place. The
            // new one is the item now; the old one is on its way out.
            if (!entry.IsFolder && !oldPath.Equals(entry.Path, StringComparison.OrdinalIgnoreCase)
                && local.Find(oldPath) is { IsFolder: false } replacement
                && (replacement.ItemID is null || replacement.ItemID == known.ID))
            {
                if (!entry.IsHydrated) throw new IOException("Waiting for the app that's saving this file.");
                local.Detach(entry.Path);
                if (replacement.ItemID is null) batch.Uploads[replacement.Path] = new PendingUpload(replacement.Path, known.ID);
                // If it's still here at the next look, it's a file of its own, such as a backup.
                batch.Retry[entry.Path] = true;
                return;
            }
            known = await SendMoveAsync(known, entry, oldPath, batch, cancel);
            if (known is null) return;
        }

        if (entry.IsFolder)
        {
            if (!entry.IsInSync) local.MarkInSync(entry.Path);
            return;
        }
        if (!entry.IsInSync)
        {
            // Without its content on disk it can't have been edited, only touched.
            if (entry.IsHydrated) batch.Uploads[entry.Path] = new PendingUpload(entry.Path, known.ID);
            else
            {
                local.MarkInSync(entry.Path);
                // A newer version may have been passed over while it looked edited.
                database.MarkForRefresh(known.ID);
            }
        }
        else if (entry is { Pin: PinState.Pinned, IsHydrated: false }) local.Hydrate(entry.Path);
        else if (entry is { Pin: PinState.Unpinned, IsHydrated: true }) local.Dehydrate(entry.Path);
    }

    private async Task SendNewAsync(LocalEntry entry, Batch batch, CancellationToken cancel)
    {
        // Attic's, but not in the database: it was reset, or this came from another account.
        if (entry.ItemID is { } unknown)
        {
            if (!entry.IsFolder && !entry.IsHydrated)
            {
                await ReplaceStrayAsync(entry, unknown, cancel);
                return;
            }
            local.Detach(entry.Path);
        }
        if (database.FindByPath(entry.Path) is { } atPath && (atPath.Kind == ItemKind.Folder) == entry.IsFolder)
        {
            batch.Seen.Add(atPath.ID);
            // An app replaced the file outright: an edit of the item that was there.
            if (!entry.IsFolder)
            {
                batch.Uploads[entry.Path] = new PendingUpload(entry.Path, atPath.ID);
                return;
            }
            var folder = await remote.ItemAsync(atPath.ID, cancel);
            local.Adopt(entry.Path, folder, null);
        }
        else if (!entry.IsFolder)
        {
            // Before the uploads, which run side by side and must find their folders made.
            await ParentAsync(entry.Path, batch, cancel);
            batch.Uploads[entry.Path] = new PendingUpload(entry.Path, null);
            return;
        }
        else
        {
            await CreateFolderAsync(entry, batch, cancel);
        }
        // A folder copied or moved in says so once, not for each thing in it.
        foreach (var child in local.Children(entry.Path))
        {
            if (child.ItemID is null) await TryAsync(child.Path, batch, () => ReconcileAsync(child, batch, cancel), cancel);
        }
    }

    /// <summary>An online-only file the database doesn't know has no content to send. The server's
    /// own item takes its place, wherever that is, or nothing if it's gone there.</summary>
    private async Task ReplaceStrayAsync(LocalEntry entry, Guid id, CancellationToken cancel)
    {
        ItemDTO? item = null;
        try { item = await remote.ItemAsync(id, cancel); }
        catch (AtticException error) when (error.Code == ApiErrorCode.NotFound) { }
        local.Delete(entry.Path);
        if (item is not null) await ApplyAllAsync([item], listNewFolders: true, cancel);
    }

    /// <summary>The synced folder something is in, sending that one first if it's new too.</summary>
    private async Task<ItemRecord> ParentAsync(string path, Batch batch, CancellationToken cancel)
    {
        var parent = RelativePath.Parent(path);
        if (database.FindByPath(parent) is { } known) return known;
        if (local.Find(parent) is not { } entry) throw new IOException("The folder is gone.");
        await ReconcileAsync(entry, batch, cancel);
        return database.FindByPath(parent) ?? throw new IOException("The folder hasn't synced yet.");
    }

    private async Task CreateFolderAsync(LocalEntry entry, Batch batch, CancellationToken cancel)
    {
        var parent = await ParentAsync(entry.Path, batch, cancel);
        ItemDTO folder;
        try
        {
            folder = await remote.CreateFolderAsync(parent.ID, entry.Name, cancel);
            observer.Record(ActivityKind.Created, folder.Name);
        }
        catch (AtticException error) when (error.Code == ApiErrorCode.NameTaken)
        {
            var existing = error.Item ?? await remote.ChildAsync(parent.ID, entry.Name, cancel);
            // The same folder made on two devices is one folder.
            if (existing is not { Kind: ItemKind.Folder })
            {
                var free = FreePath(entry.Path);
                local.Move(entry.Path, free);
                batch.Retry[free] = true;
                throw new IOException("Another item has this name.");
            }
            folder = existing;
        }
        local.Adopt(entry.Path, folder, null);
        database.Save(ItemRecord.From(folder, entry.Name));
        batch.Seen.Add(folder.ID);
    }

    /// <summary>Renames or moves on the server. When the item changed there too, this change goes
    /// on top of it: the last one wins. Returns null when it was put back instead.</summary>
    private async Task<ItemRecord?> SendMoveAsync(ItemRecord known, LocalEntry entry, string oldPath, Batch batch, CancellationToken cancel)
    {
        var parent = await ParentAsync(entry.Path, batch, cancel);
        var moved = parent.ID != known.ParentID;
        // Only the name's Windows form is on disk: moving doesn't rename "a:b" to its look-alike.
        var renamed = entry.Name != known.LocalName;
        var request = new UpdateItemRequest(renamed ? entry.Name : null, moved ? parent.ID : null, known.MetadataVersion);
        ItemDTO item;
        try
        {
            item = await UpdateAsync(known.ID, request, known.Name, cancel);
        }
        catch (AtticException error) when (error.Code is ApiErrorCode.Forbidden or ApiErrorCode.InvalidName)
        {
            if (local.Find(oldPath) is null || oldPath.Equals(entry.Path, StringComparison.OrdinalIgnoreCase)) local.Move(entry.Path, oldPath);
            observer.SetIssue(oldPath, error.Message);
            return null;
        }
        observer.Record(moved ? ActivityKind.Moved : ActivityKind.Renamed, item.Name);

        var localName = renamed ? entry.Name : known.LocalName;
        if (renamed && item.Name != entry.Name)
        {
            // The name was taken there, so the server's has "conflicted copy" in it.
            localName = ItemNames.ToLocal(item.Name);
            local.Move(entry.Path, RelativePath.Join(RelativePath.Parent(entry.Path), localName));
        }
        // The content keeps the version it's based on: a newer one arrives through the feed.
        var record = ItemRecord.From(item, localName) with
        {
            ContentVersion = known.ContentVersion, ContentHash = known.ContentHash, Size = known.Size,
        };
        database.Save(record);
        if (item.ContentVersion != known.ContentVersion) database.MarkForRefresh(item.ID);
        if (localName != entry.Name)
        {
            // Its path changed under us; the rest of the work on it waits for the next look.
            batch.Retry[database.PathOf(item.ID)!] = true;
            return null;
        }
        return record;
    }

    private async Task<ItemDTO> UpdateAsync(Guid id, UpdateItemRequest request, string currentName, CancellationToken cancel)
    {
        try
        {
            return await remote.UpdateAsync(id, request, cancel);
        }
        catch (AtticException error) when (error.Code == ApiErrorCode.VersionConflict)
        {
            var item = error.Item ?? await remote.ItemAsync(id, cancel);
            return await remote.UpdateAsync(id, request with { BaseMetadataVersion = item.MetadataVersion }, cancel);
        }
        catch (AtticException error) when (error.Code == ApiErrorCode.NameTaken)
        {
            var name = ItemNames.ConflictedCopy(request.Name ?? currentName, deviceName);
            return await remote.UpdateAsync(id, request with { Name = name }, cancel);
        }
    }

    // MARK: Uploads

    private ItemRecord SyncedParent(string path) =>
        database.FindByPath(RelativePath.Parent(path)) ?? throw new IOException("The folder hasn't synced yet.");

    private async Task UploadAsync(PendingUpload upload, Batch batch, CancellationToken cancel)
    {
        var known = upload.ItemID is { } id ? database.Get(id) : null;
        var stamp = local.Stamp(upload.Path);
        string hash;
        ItemDTO item;
        await using (var file = local.OpenRead(upload.Path))
        {
            hash = await AtticClient.HashAsync(file, cancel);
            if (known is not null && known.ContentHash == hash)
            {
                // Touched or saved without a change. If the server has a newer version, take it now.
                var current = await remote.ItemAsync(known.ID, cancel);
                await file.DisposeAsync();
                if (!local.Adopt(upload.Path, current with { ContentVersion = known.ContentVersion, Size = known.Size }, stamp)) batch.Retry[upload.Path] = true;
                else ApplyOrPostpone(current);
                return;
            }
            var progress = observer.BeginUpload(RelativePath.Name(upload.Path), file.Length, out var transfer);
            using (transfer)
            {
                try
                {
                    var target = known is not null
                        ? UploadTarget.Edit(known.ID, known.ContentVersion)
                        : UploadTarget.New(SyncedParent(upload.Path).ID, RelativePath.Name(upload.Path));
                    item = await remote.UploadAsync(file, target, hash, progress, cancel);
                }
                catch (AtticException error) when (known is not null && error.Code == ApiErrorCode.VersionConflict)
                {
                    await KeepBothAsync(upload.Path, file, stamp, hash, known, error.Item, batch, progress, cancel);
                    return;
                }
                catch (AtticException error) when (known is not null && error.Code == ApiErrorCode.NotFound)
                {
                    // Deleted there while it was edited here: the edit comes back as a new file.
                    await file.DisposeAsync();
                    if (local.Find(upload.Path) is { ItemID: not null }) local.Detach(upload.Path);
                    database.Remove(known.ID);
                    batch.Retry[upload.Path] = true;
                    return;
                }
                catch (AtticException error) when (known is null && error.Code == ApiErrorCode.NameTaken)
                {
                    // Another device saved a file with this name first. Step aside and send this one
                    // under its own name; theirs arrives through the feed.
                    await file.DisposeAsync();
                    var free = FreePath(upload.Path);
                    local.Move(upload.Path, free);
                    observer.Record(ActivityKind.Conflict, RelativePath.Name(free));
                    batch.Retry[free] = true;
                    return;
                }
            }
        }

        observer.Record(ActivityKind.Uploaded, item.Name);
        // The server has this content now, whatever happened to the file meanwhile.
        var localName = known?.LocalName ?? RelativePath.Name(upload.Path);
        database.Save(ItemRecord.From(item, localName) with { ParentID = known?.ParentID ?? item.ParentID });
        // Saved again during the upload: it's still marked changed, so it goes again.
        if (!local.Adopt(upload.Path, item, stamp)) batch.Retry[upload.Path] = true;
    }

    /// <summary>The file changed on the server since this PC's version. This edit becomes a
    /// conflicted copy beside it, and the server's version takes the original's place.</summary>
    private async Task KeepBothAsync(string path, Stream file, FileStamp stamp, string hash, ItemRecord known, ItemDTO? theirs,
        Batch batch, IProgress<long> progress, CancellationToken cancel)
    {
        theirs ??= await remote.ItemAsync(known.ID, cancel);
        if (theirs.ParentID is not { } parent) return;
        file.Position = 0;
        var name = ItemNames.ConflictedCopy(known.Name, deviceName);
        ItemDTO copy;
        try
        {
            copy = await remote.UploadAsync(file, UploadTarget.New(parent, name), hash, progress, cancel);
        }
        catch (AtticException error) when (error.Code == ApiErrorCode.NameTaken)
        {
            // A second conflict on the same file.
            file.Position = 0;
            var stamped = ItemNames.ConflictedCopy(known.Name, $"{deviceName} {DateTime.Now:yyyy-MM-dd HH.mm.ss}");
            copy = await remote.UploadAsync(file, UploadTarget.New(parent, stamped), hash, progress, cancel);
        }
        await file.DisposeAsync();
        observer.Record(ActivityKind.Conflict, copy.Name);
        ApplyOrPostpone(copy);

        // Only drop the content that's now safe in the copy.
        if (local.Stamp(path) != stamp || (local.Find(path) is { ItemID: null } && !local.Adopt(path, theirs, stamp)))
        {
            batch.Retry[path] = true;
            return;
        }
        local.SetRemoteContent(path, theirs);
        database.Save(ItemRecord.From(theirs, known.LocalName));
    }

    // MARK: Deletions

    private async Task SendDeletionsAsync(List<string> missing, Batch batch, CancellationToken cancel)
    {
        var gone = new List<ItemRecord>();
        foreach (var path in missing)
        {
            // Shallowest first, so what's inside a deleted folder goes with it.
            if (database.FindByPath(path) is not { } item || item.ID == rootID || batch.Seen.Contains(item.ID)) continue;
            if (local.Find(path) is not null || gone.Any(folder => IsInside(item, folder))) continue;
            // Inside a folder that's still being worked on.
            if (batch.Retry.Keys.Any(retry => path.StartsWith(retry + "/", StringComparison.OrdinalIgnoreCase))) continue;
            gone.Add(item);
        }
        if (gone.Count == 0) return;
        // The folder can vanish between the first look and here, such as a drive being pulled.
        if (!local.RootExists) throw new SyncRootMissingException();

        var rootSpace = database.Get(rootID)?.SpaceID;
        // Deleting a shared folder's own top leaves it, or for its owner ends it for everyone.
        var shared = gone.Where(item => item.ParentID == rootID && item.SpaceID != rootSpace).Select(item => item.Name).ToList();
        var count = gone.Sum(item => database.CountSubtree(item.ID));
        if ((shared.Count > 0 || count > LargeDeletion) && !await observer.ConfirmDeletionAsync(new DeletionRequest(count, shared), cancel))
        {
            foreach (var item in gone) await PutBackAsync(item, cancel);
            return;
        }

        foreach (var item in gone)
        {
            var path = database.PathOf(item.ID) ?? item.LocalName;
            await TryAsync(path, batch, async () =>
            {
                try
                {
                    await remote.DeleteAsync(item.ID, item.ContentVersion, cancel);
                    observer.Record(ActivityKind.Deleted, item.Name);
                    database.Remove(item.ID);
                }
                catch (AtticException error) when (error.Code == ApiErrorCode.NotFound)
                {
                    database.Remove(item.ID);
                }
                catch (AtticException error) when (error.Code is ApiErrorCode.VersionConflict or ApiErrorCode.Forbidden)
                {
                    // Changed elsewhere since this PC saw it, or not theirs to delete.
                    await PutBackAsync(item, cancel);
                    if (error.Code == ApiErrorCode.Forbidden) throw;
                }
            }, cancel);
        }
    }

    private bool IsInside(ItemRecord item, ItemRecord folder)
    {
        for (var next = item; next.ParentID is { } parent; )
        {
            if (parent == folder.ID) return true;
            if (database.Get(parent) is not { } above) return false;
            next = above;
        }
        return false;
    }

    private async Task PutBackAsync(ItemRecord item, CancellationToken cancel)
    {
        database.Remove(item.ID);
        try { await ApplyAllAsync([await remote.ItemAsync(item.ID, cancel)], listNewFolders: true, cancel); }
        catch (AtticException error) when (error.Code == ApiErrorCode.NotFound) { }
    }
}
