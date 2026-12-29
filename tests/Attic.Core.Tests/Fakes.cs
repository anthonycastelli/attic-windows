using System.Security.Cryptography;
using System.Text;
using Attic.Core.Activity;
using Attic.Core.Api;
using Attic.Core.Client;
using Attic.Core.Sync;

namespace Attic.Core.Tests;

/// <summary>An Attic server in memory, with versions, conflicts and a change feed.</summary>
internal sealed class FakeServer : IRemoteStore
{
    public static readonly Guid Root = Guid.NewGuid();
    public static readonly Guid Space = Guid.NewGuid();

    private readonly Dictionary<Guid, ItemDTO> items = [];
    private readonly Dictionary<Guid, byte[]> contents = [];
    private readonly List<(long Seq, Guid ID)> feed = [];
    private readonly Lock gate = new();
    private long seq;

    public FakeServer() => items[Root] = Make(Root, null, "", ItemKind.Folder, []);

    /// <summary>Changes before this are forgotten, as when the server compacts its log.</summary>
    public long OldestAnchor { get; set; }
    public HashSet<Guid> ReadOnly { get; } = [];
    public int Uploads { get; private set; }
    /// <summary>Names a proxy in front of the server turns down with a page of its own.</summary>
    public HashSet<string> Blocked { get; } = [];

    private static ItemDTO Make(Guid id, Guid? parent, string name, ItemKind kind, byte[] content) => new(
        id, parent, Space, name, kind, content.Length, 1, 1, kind == ItemKind.File ? Hash(content) : null,
        DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, ItemCapabilities.All, false, false);

    public static string Hash(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    private ItemDTO Save(ItemDTO item)
    {
        items[item.ID] = item;
        feed.Add((++seq, item.ID));
        return item;
    }

    // What other devices do.

    public ItemDTO AddFile(string name, string content, Guid? parent = null)
    {
        var item = Make(Guid.NewGuid(), parent ?? Root, name, ItemKind.File, Encoding.UTF8.GetBytes(content));
        contents[item.ID] = Encoding.UTF8.GetBytes(content);
        return Save(item);
    }

    public ItemDTO AddFolder(string name, Guid? parent = null, Guid? space = null) =>
        Save(Make(Guid.NewGuid(), parent ?? Root, name, ItemKind.Folder, []) with { SpaceID = space ?? Space });

    public void Edit(Guid id, string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        contents[id] = bytes;
        Save(items[id] with { ContentVersion = items[id].ContentVersion + 1, Size = bytes.Length, ContentHash = Hash(bytes) });
    }

    public void Rename(Guid id, string name, Guid? parent = null) =>
        Save(items[id] with { Name = name, ParentID = parent ?? items[id].ParentID, MetadataVersion = items[id].MetadataVersion + 1 });

    public void Trash(Guid id)
    {
        foreach (var child in items.Values.Where(item => item.ParentID == id).ToList()) Trash(child.ID);
        items.Remove(id);
        feed.Add((++seq, id));
    }

    public ItemDTO? Find(string path)
    {
        ItemDTO? item = items[Root];
        foreach (var part in path.Split('/')) item = item is null ? null : items.Values.FirstOrDefault(child => child.ParentID == item.ID && child.Name == part);
        return item;
    }

    public string Text(string path) => Encoding.UTF8.GetString(contents[Find(path)!.ID]);
    public byte[] Bytes(Guid id) => contents[id];

    public IEnumerable<string> Names => items.Values.Where(item => item.ID != Root).Select(item => item.Name).Order(StringComparer.Ordinal);

    // IRemoteStore

    private static AtticException Error(string code, ItemDTO? item = null, int status = 409) => new(AtticFailure.Api, code, code, item, status);

    private ItemDTO Existing(Guid id) => items.GetValueOrDefault(id) ?? throw Error(ApiErrorCode.NotFound, status: 404);

    public Task<ItemDTO> ItemAsync(Guid id, CancellationToken cancel)
    {
        lock (gate) return Task.FromResult(Existing(id));
    }

    public Task<ChildrenPage> ChildrenAsync(Guid id, string? cursor, CancellationToken cancel)
    {
        lock (gate) return Task.FromResult(new ChildrenPage([.. items.Values.Where(item => item.ParentID == id)], null));
    }

    public Task<ChildrenPage> IndexAsync(string? cursor, CancellationToken cancel)
    {
        lock (gate) return Task.FromResult(new ChildrenPage([.. items.Values.OrderBy(item => item.ID)], null));
    }

    public Task<ItemDTO> CreateFolderAsync(Guid parent, string name, CancellationToken cancel)
    {
        lock (gate)
        {
            if (Taken(parent, name) is { } taken) throw Error(ApiErrorCode.NameTaken, taken);
            return Task.FromResult(AddFolder(name, parent));
        }
    }

    private ItemDTO? Taken(Guid? parent, string name, Guid? except = null) =>
        items.Values.FirstOrDefault(item => item.ParentID == parent && item.Name == name && item.ID != except);

    public Task<ItemDTO> UpdateAsync(Guid id, UpdateItemRequest request, CancellationToken cancel)
    {
        lock (gate)
        {
            var item = Existing(id);
            if (ReadOnly.Contains(id)) throw Error(ApiErrorCode.Forbidden, status: 403);
            if (request.BaseMetadataVersion is { } version && version != item.MetadataVersion) throw Error(ApiErrorCode.VersionConflict, item);
            var (name, parent) = (request.Name ?? item.Name, request.ParentID ?? item.ParentID);
            if (Taken(parent, name, id) is { } taken) throw Error(ApiErrorCode.NameTaken, taken);
            Rename(id, name, parent);
            return Task.FromResult(items[id]);
        }
    }

    public Task DeleteAsync(Guid id, long baseContentVersion, CancellationToken cancel)
    {
        lock (gate)
        {
            var item = Existing(id);
            if (ReadOnly.Contains(id)) throw Error(ApiErrorCode.Forbidden, status: 403);
            if (item.ContentVersion != baseContentVersion) throw Error(ApiErrorCode.VersionConflict, item);
            Trash(id);
            return Task.CompletedTask;
        }
    }

    public Task<long> CurrentAnchorAsync(CancellationToken cancel) => Task.FromResult(seq);

    public Task<ChangesResponse> ChangesAsync(long since, CancellationToken cancel)
    {
        lock (gate)
        {
            if (since < OldestAnchor) throw Error(ApiErrorCode.AnchorExpired, status: 410);
            var changed = feed.Where(change => change.Seq > since).Select(change => change.ID).Distinct().ToList();
            return Task.FromResult(new ChangesResponse(
                [.. changed.Where(items.ContainsKey).Select(id => items[id])], [.. changed.Where(id => !items.ContainsKey(id))], seq, false));
        }
    }

    public async Task<ItemDTO> UploadAsync(Stream file, UploadTarget target, string sha256, IProgress<long>? progress, CancellationToken cancel)
    {
        if (target.Name is { } name && Blocked.Contains(name)) throw AtticException.Invalid(413);
        using var copy = new MemoryStream();
        await file.CopyToAsync(copy, cancel);
        var bytes = copy.ToArray();
        Assert.Equal(sha256, Hash(bytes));
        lock (gate)
        {
            Uploads++;
            var text = Encoding.UTF8.GetString(bytes);
            if (target.ItemID is { } id)
            {
                var item = Existing(id);
                if (item.ContentVersion != target.BaseContentVersion) throw Error(ApiErrorCode.VersionConflict, item);
                Edit(id, text);
                return items[id];
            }
            if (Taken(target.ParentID, target.Name!) is { } taken) throw Error(ApiErrorCode.NameTaken, taken);
            return AddFile(target.Name!, text, target.ParentID);
        }
    }
}

/// <summary>The Attic folder in memory, behaving like Cloud Files: a placeholder keeps its item
/// when it moves, and loses "in sync" when it's written to.</summary>
internal sealed class FakeTree(FakeServer server) : ILocalTree
{
    private sealed class Node
    {
        public required bool IsFolder { get; init; }
        public Guid? ItemID { get; set; }
        public byte[]? Content { get; set; }
        public long Size { get; set; }
        public bool InSync { get; set; }
        public PinState Pin { get; set; }
        public long Written { get; set; }
    }

    private readonly SortedDictionary<string, Node> nodes = new(StringComparer.OrdinalIgnoreCase);
    private long clock;

    public bool RootExists { get; set; } = true;
    /// <summary>Files an app has open.</summary>
    public HashSet<string> InUse { get; } = [];

    private Node At(string path) => nodes.TryGetValue(path, out var node) ? node : throw new FileNotFoundException(path);
    private void Check(string path)
    {
        if (InUse.Contains(path)) throw new IOException("In use: " + path);
    }

    // What the person and their apps do.

    public void Write(string path, string content)
    {
        Check(path);
        if (!nodes.TryGetValue(path, out var node)) nodes[path] = node = new Node { IsFolder = false };
        node.Content = Encoding.UTF8.GetBytes(content);
        node.Size = node.Content.Length;
        node.InSync = false;
        node.Written = ++clock;
    }

    public void MakeFolder(string path) => nodes[path] = new Node { IsFolder = true };
    public void Touch(string path) => At(path).InSync = false;
    public void Pin(string path, PinState pin) => At(path).Pin = pin;
    public string Read(string path) => Encoding.UTF8.GetString(At(path).Content ?? server.Bytes(At(path).ItemID!.Value));
    public IEnumerable<string> Paths => nodes.Keys;

    // ILocalTree

    public LocalEntry? Find(string path)
    {
        if (path.Length == 0) return new LocalEntry("", true, 0, FakeServer.Root, true, true, PinState.Unspecified);
        var key = nodes.Keys.FirstOrDefault(key => key.Equals(path, StringComparison.OrdinalIgnoreCase));
        if (key is null) return null;
        var node = nodes[key];
        return new LocalEntry(key, node.IsFolder, node.Size, node.ItemID, node.InSync, node.IsFolder || node.Content is not null, node.Pin);
    }

    public IReadOnlyList<LocalEntry> Children(string path) =>
        [.. nodes.Keys.Where(key => RelativePath.Parent(key).Equals(path, StringComparison.OrdinalIgnoreCase)).ToList().Select(key => Find(key)!)];

    public FileStamp Stamp(string path) => new(At(path).Size, At(path).Written);

    public Stream OpenRead(string path)
    {
        Check(path);
        return new MemoryStream(At(path).Content ?? throw new IOException("Not downloaded: " + path), writable: false);
    }

    public void CreatePlaceholder(string path, ItemDTO item)
    {
        Assert.False(nodes.ContainsKey(path), "Already there: " + path);
        Assert.True(RelativePath.Parent(path).Length == 0 || nodes.ContainsKey(RelativePath.Parent(path)), "No folder for " + path);
        nodes[path] = new Node { IsFolder = item.Kind == ItemKind.Folder, ItemID = item.ID, Size = item.Size, InSync = true };
    }

    public bool Adopt(string path, ItemDTO item, FileStamp? ifUnchangedSince)
    {
        var node = At(path);
        if (ifUnchangedSince is { } stamp && stamp != Stamp(path)) return false;
        (node.ItemID, node.InSync) = (item.ID, true);
        return true;
    }

    public void SetRemoteContent(string path, ItemDTO item)
    {
        Check(path);
        var node = At(path);
        (node.Content, node.Size, node.InSync, node.Written) = (node.Pin == PinState.Pinned ? server.Bytes(item.ID) : null, item.Size, true, ++clock);
    }

    public void MarkInSync(string path) => At(path).InSync = true;

    public void Move(string from, string to)
    {
        Check(from);
        if (!from.Equals(to, StringComparison.OrdinalIgnoreCase)) Assert.False(nodes.ContainsKey(to), "In the way: " + to);
        foreach (var key in nodes.Keys.Where(key => key.Equals(from, StringComparison.OrdinalIgnoreCase)
            || key.StartsWith(from + "/", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            var node = nodes[key];
            nodes.Remove(key);
            nodes[to + key[from.Length..]] = node;
        }
    }

    public void Delete(string path)
    {
        Check(path);
        foreach (var key in nodes.Keys.Where(key => key.Equals(path, StringComparison.OrdinalIgnoreCase)
            || key.StartsWith(path + "/", StringComparison.OrdinalIgnoreCase)).ToList()) nodes.Remove(key);
    }

    public void Detach(string path) => (At(path).ItemID, At(path).InSync) = (null, false);
    public void Hydrate(string path) => At(path).Content = server.Bytes(At(path).ItemID!.Value);
    public void Dehydrate(string path) => At(path).Content = null;
}

internal sealed class FakeObserver : ISyncObserver
{
    public List<DeletionRequest> Asked { get; } = [];
    public bool AllowDeletion { get; set; } = true;
    public Dictionary<string, string> Issues { get; } = [];

    public void Record(ActivityKind kind, string name) { }

    public IProgress<long> BeginUpload(string name, long size, out IDisposable transfer)
    {
        var begun = new TransferMonitor().Begin(TransferDirection.Upload, name, size);
        transfer = begun;
        return begun;
    }

    public void SetIssue(string path, string? message)
    {
        lock (Issues)
        {
            if (message is null) Issues.Remove(path);
            else Issues[path] = message;
        }
    }

    public Task<bool> ConfirmDeletionAsync(DeletionRequest request, CancellationToken cancel)
    {
        Asked.Add(request);
        return Task.FromResult(AllowDeletion);
    }
}
