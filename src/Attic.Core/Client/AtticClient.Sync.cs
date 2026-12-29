using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Attic.Core.Api;
using Attic.Core.Sync;

namespace Attic.Core.Client;

/// <summary>The part of the client the sync engine uses.</summary>
public sealed partial class AtticClient : IRemoteStore
{
    /// <summary>The server reads the whole file again to check it, and says nothing until it's done.</summary>
    private static readonly TimeSpan CommitTimeout = TimeSpan.FromMinutes(10);
    private const string VersionHeader = "X-Attic-Content-Version";

    // Unfinished uploads by destination and hash, so a retry carries on where it stopped.
    private readonly ConcurrentDictionary<string, Guid> unfinished = new();

    public Task<ItemDTO> ItemAsync(Guid id, CancellationToken cancel) => GetAsync<ItemDTO>(Endpoint.Item(id), cancel);

    public Task<ChildrenPage> ChildrenAsync(Guid id, string? cursor, CancellationToken cancel) =>
        GetAsync<ChildrenPage>(Endpoint.Children(id), cancel, ("limit", "500"), ("cursor", cursor));

    public Task<ChildrenPage> IndexAsync(string? cursor, CancellationToken cancel) =>
        GetAsync<ChildrenPage>(Endpoint.ItemIndex, cancel, ("limit", "500"), ("cursor", cursor));

    public Task<ItemDTO> CreateFolderAsync(Guid parent, string name, CancellationToken cancel) =>
        CallAsync<ItemDTO>(HttpMethod.Post, Endpoint.Items, new CreateFolderRequest(parent, name), cancel: cancel);

    public Task<ItemDTO> UpdateAsync(Guid id, UpdateItemRequest request, CancellationToken cancel) =>
        CallAsync<ItemDTO>(HttpMethod.Patch, Endpoint.Item(id), request, cancel: cancel);

    /// <summary>Moves an item to the trash, refused if it changed since the given version.</summary>
    public Task DeleteAsync(Guid id, long baseContentVersion, CancellationToken cancel) =>
        SendAsync(HttpMethod.Delete, Endpoint.Item(id), cancel: cancel, query: [("baseVersion", baseContentVersion.ToString())]);

    public async Task<long> CurrentAnchorAsync(CancellationToken cancel) =>
        (await GetAsync<ChangesResponse>(Endpoint.Changes, cancel)).Anchor;

    public Task<ChangesResponse> ChangesAsync(long since, CancellationToken cancel) =>
        GetAsync<ChangesResponse>(Endpoint.Changes, cancel, ("since", since.ToString()), ("limit", "500"));

    /// <summary>Waits up to 50 seconds for anything newer than the anchor.</summary>
    public Task<ChangesWaitResponse> WaitForChangesAsync(long since, CancellationToken cancel) =>
        CallAsync<ChangesWaitResponse>(HttpMethod.Get, Endpoint.ChangesWait, timeout: TimeSpan.FromSeconds(70), cancel: cancel,
            query: [("since", since.ToString()), ("timeout", "50")]);

    /// <summary>Streams a file from an offset, for Explorer to fill in as it arrives. The version
    /// is the one the bytes belong to.</summary>
    public async Task<ContentStream> OpenContentAsync(Guid id, long offset, long? length, CancellationToken cancel)
    {
        var response = await PerformAsync(address =>
        {
            var request = new HttpRequestMessage(HttpMethod.Get, address.At(Endpoint.Content(id)));
            if (offset > 0 || length is not null) request.Headers.Range = new RangeHeaderValue(offset, length is { } count ? offset + count - 1 : null);
            return request;
        }, DefaultTimeout, HttpCompletionOption.ResponseHeadersRead, cancel);
        try
        {
            if (!response.IsSuccessStatusCode)
                throw AtticException.From(await response.Content.ReadAsByteArrayAsync(cancel), (int)response.StatusCode);
            // A proxy that dropped the range sends the whole file, which would land at the wrong offset.
            if (offset > 0 && response.StatusCode != HttpStatusCode.PartialContent) throw AtticException.Invalid((int)response.StatusCode);
            long? version = response.Headers.TryGetValues(VersionHeader, out var values) && long.TryParse(values.First(), out var parsed) ? parsed : null;
            return new ContentStream(await response.Content.ReadAsStreamAsync(cancel), version, response);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    /// <summary>Uploads in chunks, resuming an unfinished session for the same destination and hash.</summary>
    public async Task<ItemDTO> UploadAsync(Stream file, UploadTarget target, string sha256, IProgress<long>? progress, CancellationToken cancel)
    {
        var size = file.Length;
        var key = $"{target.ItemID}|{target.ParentID}|{target.Name}|{target.BaseContentVersion}|{sha256}";
        UploadSessionDTO? session = null;
        if (unfinished.TryGetValue(key, out var saved))
        {
            try { session = await GetAsync<UploadSessionDTO>(Endpoint.Upload(saved), cancel); }
            catch (AtticException error) when (error.Status == 404) { }
        }
        session ??= await CallAsync<UploadSessionDTO>(HttpMethod.Post, Endpoint.Uploads,
            new CreateUploadRequest(size, sha256, target.ItemID, target.ParentID, target.Name, target.BaseContentVersion), cancel: cancel);
        unfinished[key] = session.ID;

        var received = session.ReceivedChunks.ToHashSet();
        var buffer = new byte[session.ChunkSize];
        long sent = 0;
        for (var index = 0; index < session.ChunkCount; index++)
        {
            var offset = (long)index * session.ChunkSize;
            var length = (int)Math.Min(session.ChunkSize, size - offset);
            if (!received.Contains(index))
            {
                file.Position = offset;
                await file.ReadExactlyAsync(buffer.AsMemory(0, length), cancel);
                var chunk = index;
                using var response = await PerformAsync(address =>
                {
                    var content = new ByteArrayContent(buffer, 0, length);
                    content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                    return new HttpRequestMessage(HttpMethod.Put, address.At(Endpoint.UploadChunk(session.ID, chunk))) { Content = content };
                }, TimeSpan.FromMinutes(5), cancel: cancel);
                if (!response.IsSuccessStatusCode)
                    throw AtticException.From(await response.Content.ReadAsByteArrayAsync(cancel), (int)response.StatusCode);
            }
            sent += length;
            progress?.Report(sent);
        }
        try
        {
            var item = await CommitAsync(session.ID, target, sha256, cancel);
            unfinished.TryRemove(key, out _);
            return item;
        }
        catch (AtticException error) when (error.Status is >= 400 and < 500 && error.Code != ApiErrorCode.NotAuthenticated)
        {
            // Refused for good: another try starts a new session.
            unfinished.TryRemove(key, out _);
            throw;
        }
    }

    /// <summary>Finishes an upload. A commit can succeed with its answer lost, and asking again
    /// then looks like a conflict with this very upload, so check for that before believing one.</summary>
    private async Task<ItemDTO> CommitAsync(Guid session, UploadTarget target, string sha256, CancellationToken cancel)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await CallAsync<ItemDTO>(HttpMethod.Post, Endpoint.CommitUpload(session), timeout: CommitTimeout, cancel: cancel);
            }
            catch (AtticException error) when (error.Status is 504 or 524 && attempt < 10) { }
            catch (AtticException error) when (error.Code is ApiErrorCode.VersionConflict or ApiErrorCode.NameTaken or ApiErrorCode.NotFound)
            {
                var current = error.Item;
                if (current is null && target.ItemID is { } id) current = await ItemAsync(id, cancel);
                else if (current is null && target is { ParentID: { } parent, Name: { } name }) current = await this.ChildAsync(parent, name, cancel);
                if (current is { Kind: ItemKind.File } && current.ContentHash == sha256) return current;
                // The session is gone but its destination isn't: worth another upload.
                if (error.Code == ApiErrorCode.NotFound) throw AtticException.Invalid(404);
                throw;
            }
        }
    }

    public static async Task<string> HashAsync(Stream file, CancellationToken cancel) =>
        Convert.ToHexStringLower(await SHA256.HashDataAsync(file, cancel));
}
