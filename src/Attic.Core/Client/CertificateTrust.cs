using System.Collections.Concurrent;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Attic.Core.Client;

/// <summary>Decides whether to trust a server's certificate. Away from home the system's checks
/// apply. At home Caddy signs with its own CA, accepted only when a certificate in the chain
/// matches the pin learned at sign-in.</summary>
public sealed class CertificateTrust
{
    public abstract record Policy
    {
        public sealed record System : Policy;
        public sealed record Pinned(string Pin) : Policy;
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

    /// <summary>For <see cref="SslClientAuthenticationOptions.RemoteCertificateValidationCallback"/>.</summary>
    public bool Validate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (certificate is null || chain is null) return false;
        var host = (sender as SslStream)?.TargetHostName ?? "";
        var pins = chain.ChainElements.Select(element => PinOf(element.Certificate)).ToList();
        if (pins.Count > 0) seen[host] = pins[^1];
        return Accepts(policies.GetValueOrDefault(host) ?? new Policy.System(), errors, pins,
            chain.ChainStatus.Aggregate(X509ChainStatusFlags.NoError, (all, status) => all | status.Status));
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
