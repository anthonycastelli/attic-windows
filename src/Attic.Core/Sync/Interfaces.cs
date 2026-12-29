using Attic.Core.Api;

namespace Attic.Core.Sync;

public sealed record UploadTarget(Guid? ItemID, Guid? ParentID, string? Name, long? BaseContentVersion)
{
    public static UploadTarget New(Guid parent, string name) => new(null, parent, name, null);
    public static UploadTarget Edit(Guid item, long baseVersion) => new(item, null, null, baseVersion);
}

/// <summary>A file's bytes from the server, and the version they belong to.</summary>
public sealed class ContentStream(Stream stream, long? version, IDisposable? owner = null) : IDisposable
{
    public Stream Stream { get; } = stream;
    public long? Version { get; } = version;

    public void Dispose()
    {
        Stream.Dispose();
        owner?.Dispose();
    }
}

/// <summary>The server, as the sync engine sees it. AtticClient is the real one.</summary>
public interface IRemoteStore
{
    Task<ItemDTO> ItemAsync(Guid id, CancellationToken cancel);
    Task<ChildrenPage> ChildrenAsync(Guid id, string? cursor, CancellationToken cancel);
    Task<ChildrenPage> IndexAsync(string? cursor, CancellationToken cancel);
    Task<ItemDTO> CreateFolderAsync(Guid parent, string name, CancellationToken cancel);
    Task<ItemDTO> UpdateAsync(Guid id, UpdateItemRequest request, CancellationToken cancel);
    Task DeleteAsync(Guid id, long baseContentVersion, CancellationToken cancel);
    Task<long> CurrentAnchorAsync(CancellationToken cancel);
    Task<ChangesResponse> ChangesAsync(long since, CancellationToken cancel);
    Task<ItemDTO> UploadAsync(Stream file, UploadTarget target, string sha256, IProgress<long>? progress, CancellationToken cancel);
}

public static class RemoteStoreExtensions
{
    public static async IAsyncEnumerable<ItemDTO> AllChildrenAsync(this IRemoteStore remote, Guid id,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancel)
    {
        string? cursor = null;
        do
        {
            var page = await remote.ChildrenAsync(id, cursor, cancel);
            foreach (var item in page.Items) yield return item;
            cursor = page.NextCursor;
        } while (cursor is not null);
    }

    public static async Task<ItemDTO?> ChildAsync(this IRemoteStore remote, Guid parent, string name, CancellationToken cancel)
    {
        await foreach (var item in remote.AllChildrenAsync(parent, cancel))
        {
            if (item.Name == name) return item;
        }
        return null;
    }
}

public enum PinState
{
    Unspecified,
    /// <summary>Always keep on this device.</summary>
    Pinned,
    /// <summary>Free up space.</summary>
    Unpinned,
}

/// <summary>What's on disk at a path. ItemID is set for a file or folder Attic manages (a
/// placeholder, downloaded or not) and null for one made here that hasn't synced yet.</summary>
public sealed record LocalEntry(string Path, bool IsFolder, long Size, Guid? ItemID, bool IsInSync, bool IsHydrated, PinState Pin, bool IsLink = false)
{
    public string Name => RelativePath.Name(Path);
}

/// <summary>Tells whether a file changed between two looks at it.</summary>
public readonly record struct FileStamp(long Size, long Written);

/// <summary>The Attic folder on this PC. CloudFiles' LocalTree is the real one; tests use a
/// simulated one. Methods throw IOException when a file is in use.</summary>
public interface ILocalTree
{
    /// <summary>False when the Attic folder itself is gone, which must never look like deleting everything.</summary>
    bool RootExists { get; }

    /// <summary>What's at a path, matched ignoring case, with the name's real casing in Path.</summary>
    LocalEntry? Find(string path);
    IReadOnlyList<LocalEntry> Children(string path);
    FileStamp Stamp(string path);
    Stream OpenRead(string path);

    /// <summary>Makes an online-only file or a folder. One under a kept folder starts downloading.</summary>
    void CreatePlaceholder(string path, ItemDTO item);

    /// <summary>Makes what's at the path the local copy of the item, in sync, keeping its content.
    /// False, with nothing changed, when the file no longer matches the stamp.</summary>
    bool Adopt(string path, ItemDTO item, FileStamp? ifUnchangedSince);

    /// <summary>Replaces a file's content with the server's newer version, downloaded when next
    /// opened, or now if it's kept on this device. Drops the local content.</summary>
    void SetRemoteContent(string path, ItemDTO item);

    void MarkInSync(string path);
    void Move(string from, string to);
    void Delete(string path);

    /// <summary>Makes a downloaded file or a folder an ordinary one Attic doesn't manage.</summary>
    void Detach(string path);

    /// <summary>Starts downloading in the background, or frees the space.</summary>
    void Hydrate(string path);
    void Dehydrate(string path);
}

/// <summary>What the engine tells the app, and what it asks.</summary>
public interface ISyncObserver
{
    void Record(Activity.ActivityKind kind, string name);
    IProgress<long> BeginUpload(string name, long size, out IDisposable transfer);

    /// <summary>Something needs the person: no space, no permission, a name the server refuses.
    /// Null clears the path's problem.</summary>
    void SetIssue(string path, string? message);

    /// <summary>Asks before a deletion that's unusually large or leaves or unshares a shared
    /// folder. False puts everything back.</summary>
    Task<bool> ConfirmDeletionAsync(DeletionRequest request, CancellationToken cancel);
}

public sealed record DeletionRequest(int ItemCount, IReadOnlyList<string> SharedFolders);
