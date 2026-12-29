using System.Collections.Concurrent;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Attic.Core.Client;

/// <summary>Decides whether to trust a server's certificate. Away from home the system's checks
/// apply. At home Caddy signs with its own CA, accepted when the chain leads to the root the server
/// shared. Caddy doesn't send that root, and replaces the intermediate below it every week, so a pin
/// of what was sent (all that servers before 0.2.9 allow) stops matching within days.</summary>
public sealed class CertificateTrust
{
    public abstract record Policy
    {
        public sealed record System : Policy;
        public sealed record Pinned(string Pin) : Policy;
        /// <summary>Accept a chain signed by this root certificate (DER, base64).</summary>
        public sealed record Anchored(string Root) : Policy;
        /// <summary>First contact with a home server: accept, and report the pin to remember.</summary>
        public sealed record TrustOnFirstUse : Policy;
    }

    // What a private CA's chain may be missing. Anything else (a bad signature, expiry) is refused.
    private const X509ChainStatusFlags PrivateCA = X509ChainStatusFlags.UntrustedRoot | X509ChainStatusFlags.PartialChain
        | X509ChainStatusFlags.RevocationStatusUnknown | X509ChainStatusFlags.OfflineRevocation;

    private readonly ConcurrentDictionary<string, Policy> policies = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> seen = new(StringComparer.OrdinalIgnoreCase);

    public void SetPolicy(Policy policy, string host) => policies[host] = policy;

    public string? LastPin(string host) => seen.GetValueOrDefault(host);

    /// <summary>SHA-256 of the certificate, lowercase hex: the same pin the Mac app keeps.</summary>
    public static string PinOf(X509Certificate2 certificate) => Convert.ToHexStringLower(SHA256.HashData(certificate.RawData));

    /// <summary>The pin of a root the server shared, or null if it isn't a certificate.</summary>
    public static string? PinOfRoot(string? root)
    {
        using var certificate = Load(root);
        return certificate is null ? null : PinOf(certificate);
    }

    private static X509Certificate2? Load(string? root)
    {
        if (root is null) return null;
        try { return X509CertificateLoader.LoadCertificate(Convert.FromBase64String(root)); }
        catch (Exception error) when (error is FormatException or CryptographicException) { return null; }
    }

    /// <summary>For <see cref="SslClientAuthenticationOptions.RemoteCertificateValidationCallback"/>.</summary>
    public bool Validate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (certificate is null || chain is null) return false;
        var host = (sender as SslStream)?.TargetHostName ?? "";
        var pins = chain.ChainElements.Select(element => PinOf(element.Certificate)).ToList();
        if (pins.Count > 0) seen[host] = pins[^1];
        var policy = policies.GetValueOrDefault(host) ?? new Policy.System();
        if (policy is Policy.Anchored anchored)
        {
            return errors == SslPolicyErrors.None || (certificate is X509Certificate2 leaf
                && LeadsTo(anchored.Root, leaf, [.. chain.ChainPolicy.ExtraStore, .. chain.ChainElements.Select(element => element.Certificate)], errors));
        }
        return Accepts(policy, errors, pins,
            chain.ChainStatus.Aggregate(X509ChainStatusFlags.NoError, (all, status) => all | status.Status));
    }

    /// <summary>Whether the root signed this certificate, through the others the server sent. The host
    /// name must match too: the root signs for every name the server has.</summary>
    internal static bool LeadsTo(string root, X509Certificate2 leaf, X509Certificate2Collection sent, SslPolicyErrors errors)
    {
        if ((errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != 0) return false;
        using var anchor = Load(root);
        if (anchor is null) return false;
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(anchor);
        chain.ChainPolicy.ExtraStore.AddRange(sent);
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1")); // Server authentication.
        // Caddy's own authority publishes no revocation list.
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.DisableCertificateDownloads = true;
        return chain.Build(leaf);
    }

    internal static bool Accepts(Policy policy, SslPolicyErrors errors, IReadOnlyCollection<string> pins, X509ChainStatusFlags status)
    {
        if (errors == SslPolicyErrors.None) return true;
        if ((status & ~PrivateCA) != 0) return false;
        return policy switch
        {
            Policy.Pinned pinned => pins.Contains(pinned.Pin, StringComparer.OrdinalIgnoreCase),
            Policy.TrustOnFirstUse => true,
            _ => false,
        };
    }

    /// <summary>A short, readable form of a pin: "3F2A 91C0 …".</summary>
    public static string DisplayFingerprint(string pin) =>
        string.Join(' ', pin.ToUpperInvariant()[..Math.Min(16, pin.Length)].Chunk(4).Select(part => new string(part)));

    public HttpClient MakeClient()
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(15),
            AllowAutoRedirect = false,
            SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = Validate },
        };
        // Each request sets its own limit: a change wait or a commit outlasts any one default.
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"Attic/{AppVersion.Current} (Windows)");
        return client;
    }
}

public static class AppVersion
{
    public static string Current { get; } = typeof(AppVersion).Assembly.GetName().Version?.ToString(3) ?? "0";
}
