using System.Security.Cryptography;
using System.Text;
using Attic.Core.Api;

namespace Attic.Core.Client;

/// <summary>What a new device learns about a server before signing in.</summary>
public sealed record ServerProbe(Uri Url, ServerInfo Info, string? ObservedPin, bool IsPubliclyTrusted)
{
    /// <summary>The public https address a browser can open for this server, if it has one.</summary>
    public Uri? BrowserBase => IsPubliclyTrusted && Url.Scheme == "https" ? Url : Info.RemoteURL;

    /// <summary>The root the server shared, if it's a certificate.</summary>
    internal string? Root => CertificateTrust.PinOfRoot(Info.LanRootCertificate) is null ? null : Info.LanRootCertificate;

    public string? Pin => IsPubliclyTrusted ? null : CertificateTrust.PinOfRoot(Info.LanRootCertificate) ?? Info.LanCertificatePin ?? ObservedPin;

    internal CertificateTrust.Policy Trust =>
        IsPubliclyTrusted ? new CertificateTrust.Policy.System()
        : Root is { } root ? new CertificateTrust.Policy.Anchored(root)
        : Pin is { } pin ? new CertificateTrust.Policy.Pinned(pin)
        : new CertificateTrust.Policy.System();
}

public static class SignIn
{
    /// <summary>Asks an address what server it is. Accepts a home certificate on first use and
    /// reports its pin.</summary>
    public static async Task<ServerProbe> ProbeAsync(Uri url, string? expectedPin = null, CancellationToken cancel = default)
    {
        // A publicly trusted certificate first.
        ServerInfo? info = null;
        try { info = (await AskAsync(url, new CertificateTrust.Policy.System(), cancel)).Info; }
        catch (HttpRequestException) when (url.Scheme == "https") { }
        if (info is not null)
        {
            if (url.Scheme == "https") return new ServerProbe(url, info, null, true);
            // The address browsers use at home is plain HTTP: prefer the HTTPS one beside it.
            if (info.LanSecureURL is { Scheme: "https" } secure)
            {
                try { return await ProbeAsync(secure, info.LanCertificatePin, cancel); }
                catch (Exception error) when (error is HttpRequestException or AtticException) { }
            }
            return new ServerProbe(url, info, null, false);
        }
        var (found, pin) = await AskAsync(url, expectedPin is null
            ? new CertificateTrust.Policy.TrustOnFirstUse() : new CertificateTrust.Policy.Pinned(expectedPin), cancel);
        return new ServerProbe(url, found, pin, false);
    }

    private static async Task<(ServerInfo Info, string? Pin)> AskAsync(Uri url, CertificateTrust.Policy policy, CancellationToken cancel)
    {
        var trust = new CertificateTrust();
        trust.SetPolicy(policy, url.Host);
        using var http = trust.MakeClient();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            using var response = await http.GetAsync(url.At(Endpoint.ServerInfo), limit.Token);
            var data = await response.Content.ReadAsByteArrayAsync(limit.Token);
            if (!response.IsSuccessStatusCode) throw AtticException.From(data, (int)response.StatusCode);
            return (AtticJson.Decode<ServerInfo>(data), trust.LastPin(url.Host));
        }
        catch (System.Text.Json.JsonException) { throw AtticException.Invalid(200); }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { throw AtticException.Offline(); }
    }

    public static Task<AtticClient> WithPasswordAsync(ServerProbe probe, string username, string password, string? totp, AccountStore store) =>
        SendAsync(probe, Endpoint.Login, new LoginRequest(username, password, Environment.MachineName, DevicePlatform.Current, totp), store);

    public static Task<AtticClient> WithInviteAsync(ServerProbe probe, string code, string password, AccountStore store) =>
        SendAsync(probe, Endpoint.RedeemInvite, new RedeemInviteRequest(code, password, Environment.MachineName, DevicePlatform.Current), store);

    /// <summary>Trades the code from a browser sign-in for tokens; the verifier proves this app started it.</summary>
    public static Task<AtticClient> WithBrowserCodeAsync(ServerProbe probe, string code, string verifier, string? totp, AccountStore store) =>
        SendAsync(probe, Endpoint.ExchangeCode, new ExchangeCodeRequest(code, verifier, Environment.MachineName, DevicePlatform.Current, totp), store);

    private static async Task<AtticClient> SendAsync<T>(ServerProbe probe, string path, T body, AccountStore store)
    {
        var trust = new CertificateTrust();
        trust.SetPolicy(probe.Trust, probe.Url.Host);
        using var http = trust.MakeClient();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        TokenResponse tokens;
        try
        {
            using var content = new ByteArrayContent(AtticJson.Encode(body));
            content.Headers.ContentType = new("application/json");
            using var response = await http.PostAsync(probe.Url.At(path), content, limit.Token);
            var data = await response.Content.ReadAsByteArrayAsync(limit.Token);
            if (!response.IsSuccessStatusCode) throw AtticException.From(data, (int)response.StatusCode);
            tokens = AtticJson.Decode<TokenResponse>(data);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException) { throw AtticException.Offline(error); }

        // The address used to sign in is the home one unless it's publicly trusted.
        var info = probe.Info;
        var account = new ServerAccount(
            info.ServerID, info.Name,
            LanURL: probe.IsPubliclyTrusted ? info.LanSecureURL ?? info.LanURL : probe.Url,
            RemoteURL: probe.IsPubliclyTrusted ? info.RemoteURL ?? probe.Url : info.RemoteURL,
            CertificatePin: probe.Pin ?? CertificateTrust.PinOfRoot(info.LanRootCertificate) ?? info.LanCertificatePin,
            tokens.DeviceID, tokens.User,
            HomeWebURL: info.LanURL, info.Features, info.Version, info.LatestRelease, probe.Root);
        store.Vault.Write(tokens.RefreshToken);
        store.Save(account);
        return new AtticClient(account, store, tokens);
    }
}

/// <summary>Google, Apple and passkey sign-in, which run on the server's pages in the default
/// browser and come back on attic://auth.</summary>
public sealed class BrowserSignIn
{
    public string Verifier { get; } = Base64Url(RandomNumberGenerator.GetBytes(64));

    private string Challenge => Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(Verifier)));

    public Uri ProviderURL(Uri address, string provider) =>
        address.At($"auth/{provider}/start", ("intent", "app"), ("code_challenge", Challenge));

    /// <summary>A passkey stands in for the two-factor code, so its exchange needs none.</summary>
    public Uri PasskeyURL(Uri address) => address.At("login/passkey", ("intent", "app"), ("code_challenge", Challenge));

    /// <summary>What the server sent the browser back with: a code, or why not.</summary>
    public static (string? Code, string? Error)? ReadCallback(Uri url)
    {
        if (url.Scheme != "attic" || url.Host != "auth") return null;
        var query = Query(url);
        return (query.GetValueOrDefault("code"), query.GetValueOrDefault("error"));
    }

    internal static Dictionary<string, string> Query(Uri url) => url.Query.TrimStart('?')
        .Split('&', StringSplitOptions.RemoveEmptyEntries)
        .Select(pair => pair.Split('=', 2))
        .GroupBy(pair => pair[0])
        .ToDictionary(group => group.Key, group => Uri.UnescapeDataString(group.First().ElementAtOrDefault(1)?.Replace('+', ' ') ?? ""));

    private static string Base64Url(byte[] data) => Convert.ToBase64String(data).Replace('+', '-').Replace('/', '_').TrimEnd('=');
}

/// <summary>An invite, as https://server/join/CODE or attic://join?server=…&amp;code=….</summary>
public sealed record InviteLink(Uri Server, string Code)
{
    public static InviteLink? Parse(string text)
    {
        if (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out var url)) return null;
        if (url.Scheme is "http" or "https")
        {
            var parts = url.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2 || parts[^2] != "join") return null;
            var path = string.Join('/', parts[..^2]);
            return new InviteLink(new Uri(url.GetLeftPart(UriPartial.Authority) + (path.Length == 0 ? "" : "/" + path)), Uri.UnescapeDataString(parts[^1]));
        }
        if (url.Scheme != "attic" || url.Host != "join") return null;
        var query = BrowserSignIn.Query(url);
        return query.TryGetValue("server", out var server) && query.TryGetValue("code", out var code)
            && Uri.TryCreate(server, UriKind.Absolute, out var address) && address.Scheme is "http" or "https"
            ? new InviteLink(address, code) : null;
    }

    /// <summary>Accepts attic.example.com, a full address, or an invite link.</summary>
    public static Uri? ServerAddress(string text)
    {
        text = text.Trim();
        if (text.Length == 0) return null;
        if (Parse(text) is { } invite) return invite.Server;
        return Uri.TryCreate(text.Contains("://") ? text : "https://" + text, UriKind.Absolute, out var url)
            && url.Scheme is "http" or "https" && url.Host.Length > 0 ? url : null;
    }
}
