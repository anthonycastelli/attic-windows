using System.Net.NetworkInformation;
using Attic.Core.Api;

namespace Attic.Core.Client;

public enum RouteKind { Offline, Home, Away }

/// <summary>Which address the device is using right now.</summary>
public sealed record Route(RouteKind Kind, Uri? BaseURL)
{
    public static readonly Route Offline = new(RouteKind.Offline, null);

    public string Label => Kind switch
    {
        RouteKind.Home => "At home",
        RouteKind.Away => "Away from home",
        _ => "Offline",
    };
}

/// <summary>Picks the home or the public address and switches as the network changes. The home
/// address counts only if the server there reports the server ID saved at sign-in.</summary>
public sealed class Connection : IDisposable
{
    private static readonly TimeSpan RouteLifetime = TimeSpan.FromMinutes(5);

    private readonly AccountStore? store;
    private readonly CertificateTrust trust = new();
    private readonly Lock gate = new();
    private Route? route;
    private Route reported = Route.Offline;
    private DateTime checkedAt = DateTime.MinValue;
    private Task<Route>? probing;
    private int generation;

    public Connection(ServerAccount account, AccountStore? store)
    {
        Account = account;
        this.store = store;
        Http = trust.MakeClient();
        ApplyTrust(account);
        NetworkChange.NetworkAddressChanged += NetworkChanged;
    }

    public HttpClient Http { get; }
    public ServerAccount Account { get; private set; }

    /// <summary>The host of an address that last answered as a different server, if neither
    /// address answered as this one.</summary>
    public string? DifferentServerHost { get; private set; }

    /// <summary>Raised on a background thread.</summary>
    public event Action<Route>? RouteChanged;

    private void ApplyTrust(ServerAccount account)
    {
        if (account.LanURL is not { } lan) return;
        trust.SetPolicy(account.HomeTrust, lan.Host);
    }

    private async void NetworkChanged(object? sender, EventArgs e)
    {
        Invalidate();
        try { await CurrentRouteAsync(); }
        catch (Exception) { /* The next request probes again. */ }
    }

    /// <summary>Forgets the current choice, after a network change or a failed request.</summary>
    public void Invalidate()
    {
        lock (gate)
        {
            route = null;
            probing = null;
            generation++;
        }
    }

    public Task<Route> CurrentRouteAsync()
    {
        lock (gate)
        {
            if (route is { Kind: not RouteKind.Offline } && DateTime.UtcNow - checkedAt < RouteLifetime) return Task.FromResult(route);
            if (probing is null)
            {
                var current = generation;
                // Started off the lock: it takes it again to finish.
                probing = Task.Run(() => ProbeAsync(current));
            }
            return probing;
        }
    }

    public async Task<Uri> BaseURLAsync()
    {
        var current = await CurrentRouteAsync();
        if (current.BaseURL is { } url) return url;
        throw DifferentServerHost is { } host ? AtticException.DifferentServer(host) : AtticException.Offline();
    }

    private async Task<Route> ProbeAsync(int started)
    {
        var account = Account;
        string? different = null;
        var found = Route.Offline;
        ServerInfo? info = null;
        // Home first, briefly: away from home nothing answers there.
        foreach (var (kind, url, seconds) in new[] { (RouteKind.Home, account.LanURL, 2), (RouteKind.Away, account.RemoteURL, 10) })
        {
            if (url is null) continue;
            info = await AskAsync(url, TimeSpan.FromSeconds(seconds));
            if (info is null) continue;
            if (info.ServerID == account.ServerID)
            {
                found = new Route(kind, url);
                different = null;
                break;
            }
            different = url.Host;
            info = null;
        }

        var changed = false;
        lock (gate)
        {
            // The network changed meanwhile: a newer probe has the say.
            if (started == generation)
            {
                probing = null;
                route = found;
                checkedAt = DateTime.UtcNow;
                DifferentServerHost = found.Kind == RouteKind.Offline ? different : null;
                changed = reported != found;
                reported = found;
            }
        }
        if (info is not null) Adopt(info, found);
        if (changed) RouteChanged?.Invoke(found);
        return found;
    }

    private async Task<ServerInfo?> AskAsync(Uri address, TimeSpan timeout)
    {
        using var limit = new CancellationTokenSource(timeout);
        try
        {
            using var response = await Http.GetAsync(address.At(Endpoint.ServerInfo), limit.Token);
            if (!response.IsSuccessStatusCode) return null;
            return AtticJson.Decode<ServerInfo>(await response.Content.ReadAsByteArrayAsync(limit.Token));
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>Takes in the addresses the server reports. A public address it doesn't know about
    /// (the owner's own tunnel) is kept while it works.</summary>
    internal void Adopt(ServerInfo info, Route? over = null)
    {
        lock (gate)
        {
            var next = Account.With(info);
            if (next.RemoteURL is null && over is { Kind: RouteKind.Away }) next = next with { RemoteURL = over.BaseURL };
            if (next == Account) return;
            var trustChanged = next.HomeTrust != Account.HomeTrust;
            Account = next;
            ApplyTrust(next);
            // Home may have been refused only for its certificate, which the server has just told us
            // how to check: look for it again with the next request, not in five minutes.
            if (trustChanged && route is { Kind: RouteKind.Away }) checkedAt = DateTime.MinValue;
            store?.Save(next);
        }
    }

    internal void SetUser(UserDTO user)
    {
        lock (gate)
        {
            if (Account.User == user) return;
            Account = Account with { User = user };
            store?.Save(Account);
        }
    }

    public void Dispose()
    {
        NetworkChange.NetworkAddressChanged -= NetworkChanged;
        Http.Dispose();
    }
}

public static class UriExtensions
{
    /// <summary>Adds a path to a base address, keeping any path the base already has.</summary>
    public static Uri At(this Uri address, string path, params (string Name, string? Value)[] query)
    {
        var text = address.AbsoluteUri.TrimEnd('/') + "/" + path;
        var set = query.Where(pair => pair.Value is not null)
            .Select(pair => $"{Uri.EscapeDataString(pair.Name)}={Uri.EscapeDataString(pair.Value!)}").ToList();
        return new Uri(set.Count == 0 ? text : $"{text}?{string.Join('&', set)}");
    }
}
