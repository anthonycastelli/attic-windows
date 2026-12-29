using System.Net;
using System.Net.Http.Headers;
using Attic.Core.Api;

namespace Attic.Core.Client;

/// <summary>Talks to one Attic server for the signed-in account.</summary>
public sealed partial class AtticClient : IDisposable
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan[] ServerRetryDelays = [TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3)];

    private readonly AccountStore store;
    private readonly Tokens tokens;

    public AtticClient(ServerAccount account, AccountStore store, TokenResponse? initial = null)
    {
        this.store = store;
        Connection = new Connection(account, store);
        tokens = new Tokens(store.Vault);
        if (initial is not null) tokens.Set(initial);
    }

    public Connection Connection { get; }
    public ServerAccount Account => Connection.Account;

    /// <summary>The client for the saved account, if this device is signed in.</summary>
    public static AtticClient? Restore(AccountStore store)
    {
        if (store.Load() is not { } account) return null;
        try
        {
            if (store.Vault.Read() is null) return null;
        }
        catch (Exception)
        {
            // A vault that can't be read right now doesn't mean the token is gone.
        }
        return new AtticClient(account, store);
    }

    /// <summary>Signs this device out on the server and forgets the account.</summary>
    public async Task SignOutAsync()
    {
        try
        {
            if (store.Vault.Read() is { } token) await SendAsync(HttpMethod.Post, Endpoint.Logout, new RefreshRequest(token));
        }
        catch (Exception)
        {
            // Offline or already refused: forget it here all the same.
        }
        Forget();
    }

    public void Forget()
    {
        tokens.Clear();
        store.SignOut();
    }

    public void Dispose() => Connection.Dispose();

    // Requests

    private async Task<TokenResponse> RefreshAsync(string token)
    {
        try
        {
            return await RefreshOnceAsync(token);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
        {
            // The server still takes the previous token when its answer was lost.
            Connection.Invalidate();
            try { return await RefreshOnceAsync(token); }
            catch (Exception again) when (again is HttpRequestException or OperationCanceledException) { throw AtticException.Offline(again); }
        }
    }

    private async Task<TokenResponse> RefreshOnceAsync(string token)
    {
        var address = await Connection.BaseURLAsync();
        using var limit = new CancellationTokenSource(DefaultTimeout);
        using var response = await Connection.Http.PostAsync(address.At(Endpoint.Refresh), Json(new RefreshRequest(token)), limit.Token);
        var data = await response.Content.ReadAsByteArrayAsync(limit.Token);
        if (!response.IsSuccessStatusCode)
        {
            var error = AtticException.From(data, (int)response.StatusCode);
            throw error.Code == ApiErrorCode.NotAuthenticated ? AtticException.NotSignedIn() : error;
        }
        var tokens = AtticJson.Decode<TokenResponse>(data);
        Connection.SetUser(tokens.User);
        return tokens;
    }

    /// <summary>Sends a request on the current route. A failed connection picks the route again
    /// and tries once more; an expired token refreshes once; a brief server error waits and
    /// retries. The caller disposes the response.</summary>
    private async Task<HttpResponseMessage> PerformAsync(Func<Uri, HttpRequestMessage> build, TimeSpan timeout,
        HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead, CancellationToken cancel = default)
    {
        var reconnected = false;
        string? refused = null;
        var retries = 0;
        while (true)
        {
            var address = await Connection.BaseURLAsync();
            var token = await tokens.GetAsync(RefreshAsync, refused, cancel);
            using var request = build(address);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            limit.CancelAfter(timeout);
            HttpResponseMessage response;
            try
            {
                response = await Connection.Http.SendAsync(request, completion, limit.Token);
            }
            catch (Exception error) when (!cancel.IsCancellationRequested && error is HttpRequestException or OperationCanceledException)
            {
                cancel.ThrowIfCancellationRequested();
                Connection.Invalidate();
                if (reconnected) throw AtticException.Offline(error);
                reconnected = true;
                continue;
            }
            if (response.StatusCode == HttpStatusCode.Unauthorized && refused is null)
            {
                refused = token;
                response.Dispose();
                continue;
            }
            // Safe to send again: the server rolled back, or a proxy's server didn't answer.
            if ((int)response.StatusCode is 500 or 502 or 503 && retries < ServerRetryDelays.Length)
            {
                response.Dispose();
                await Task.Delay(ServerRetryDelays[retries++], cancel);
                continue;
            }
            return response;
        }
    }

    private static ByteArrayContent Json<T>(T body)
    {
        var content = new ByteArrayContent(AtticJson.Encode(body));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return content;
    }

    private async Task<byte[]> SendAsync(HttpMethod method, string path, object? body = null, TimeSpan? timeout = null,
        CancellationToken cancel = default, params (string, string?)[] query)
    {
        using var response = await PerformAsync(address => new HttpRequestMessage(method, address.At(path, query))
        {
            Content = body is null ? null : Json(body),
        }, timeout ?? DefaultTimeout, cancel: cancel);
        var data = await response.Content.ReadAsByteArrayAsync(cancel);
        return response.IsSuccessStatusCode ? data : throw AtticException.From(data, (int)response.StatusCode);
    }

    private async Task<T> CallAsync<T>(HttpMethod method, string path, object? body = null, TimeSpan? timeout = null,
        CancellationToken cancel = default, params (string, string?)[] query)
    {
        var data = await SendAsync(method, path, body, timeout, cancel, query);
        try { return AtticJson.Decode<T>(data); }
        catch (System.Text.Json.JsonException) { throw AtticException.Invalid(200); }
    }

    private Task<T> GetAsync<T>(string path, CancellationToken cancel = default, params (string, string?)[] query) =>
        CallAsync<T>(HttpMethod.Get, path, cancel: cancel, query: query);

    // Account

    public async Task<ServerInfo> ServerInfoAsync()
    {
        var info = await GetAsync<ServerInfo>(Endpoint.ServerInfo);
        Connection.Adopt(info, await Connection.CurrentRouteAsync());
        return info;
    }

    public async Task<UserDTO> MeAsync()
    {
        var user = await GetAsync<UserDTO>(Endpoint.Me);
        Connection.SetUser(user);
        return user;
    }

    public Task<List<DeviceDTO>> DevicesAsync() => GetAsync<List<DeviceDTO>>(Endpoint.MyDevices);
    public Task SignOutDeviceAsync(Guid id) => SendAsync(HttpMethod.Delete, Endpoint.MyDevice(id));
    public Task<SpaceReport> SpaceReportAsync() =>
        CallAsync<SpaceReport>(HttpMethod.Get, Endpoint.MyStorage, timeout: TimeSpan.FromSeconds(60));

    // Sharing

    /// <summary>The plain public link for Copy Attic Link: the same one each time.</summary>
    public Task<ShareLinkDTO> CopyLinkAsync(Guid id) => CreateLinkAsync(id, new CreateShareLinkRequest(ShareLinkKind.Public));
    public Task<ShareLinkDTO> CreateLinkAsync(Guid id, CreateShareLinkRequest request) =>
        CallAsync<ShareLinkDTO>(HttpMethod.Post, Endpoint.ItemLinks(id), request);
    public Task<List<ShareLinkDTO>> LinksAsync(Guid id) => GetAsync<List<ShareLinkDTO>>(Endpoint.ItemLinks(id));
    public Task RevokeLinkAsync(Guid id) => SendAsync(HttpMethod.Delete, Endpoint.Link(id));
    public Task<LinkPreferencesDTO> LinkPreferencesAsync() => GetAsync<LinkPreferencesDTO>(Endpoint.MyLinkPreferences);
    public Task<LinkPreferencesDTO> SetPublicLinkExpiryAsync(int days) =>
        CallAsync<LinkPreferencesDTO>(HttpMethod.Put, Endpoint.MyLinkPreferences, new UpdateLinkPreferencesRequest(days));
    public Task<SharingInfoDTO> SharingAsync(Guid id) => GetAsync<SharingInfoDTO>(Endpoint.ItemSharing(id));
    public Task<SharingInfoDTO> ShareAsync(Guid id, string username, string role) =>
        CallAsync<SharingInfoDTO>(HttpMethod.Post, Endpoint.ShareFolder(id), new ShareFolderRequest(username, role));
    public Task RemoveMemberAsync(Guid user, Guid space) => SendAsync(HttpMethod.Delete, Endpoint.SpaceMember(space, user));
    public Task<List<PersonDTO>> PeopleAsync() => GetAsync<List<PersonDTO>>(Endpoint.People);
    public Uri? WebURL(Guid id) => Account.WebURL?.At(Endpoint.WebItem(id));

    // Versions, search, comments and notifications

    public Task<List<VersionDTO>> VersionsAsync(Guid id) => GetAsync<List<VersionDTO>>(Endpoint.Versions(id));
    public Task<ItemDTO> RestoreVersionAsync(Guid id, long version) => CallAsync<ItemDTO>(HttpMethod.Post, Endpoint.RestoreVersion(id, version));
    public Task<List<ItemDTO>> SearchAsync(string text, CancellationToken cancel = default) =>
        GetAsync<List<ItemDTO>>(Endpoint.Search, cancel, ("q", text));
    public Task<List<CommentDTO>> CommentsAsync(Guid id) => GetAsync<List<CommentDTO>>(Endpoint.Comments(id));
    public Task<CommentDTO> AddCommentAsync(Guid id, string body) =>
        CallAsync<CommentDTO>(HttpMethod.Post, Endpoint.Comments(id), new CreateCommentRequest(body));
    public Task<NotificationsPage> NotificationsAsync() => GetAsync<NotificationsPage>(Endpoint.Notifications);
    public Task<NotificationsPage> MarkNotificationsReadAsync(IReadOnlyList<Guid>? ids = null) =>
        CallAsync<NotificationsPage>(HttpMethod.Post, Endpoint.ReadNotifications, new ReadNotificationsRequest(ids));

    /// <summary>A JPEG at most 256 or 1024 ("large") pixels a side, or null when there's none.</summary>
    public async Task<byte[]?> ThumbnailAsync(Guid id, long version, bool large = false, CancellationToken cancel = default)
    {
        try
        {
            return await SendAsync(HttpMethod.Get, Endpoint.Thumbnail(id), cancel: cancel,
                query: [("size", large ? "large" : "small"), ("v", version.ToString())]);
        }
        catch (AtticException error) when (error.Status == 404) { return null; }
    }
}
