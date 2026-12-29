using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Attic.Core.Api;
using Attic.Core.Client;

namespace Attic.Core.Tests;

/// <summary>The home address's certificate, signed the way Caddy does it: the server sends the leaf
/// and the intermediate, never the root, and replaces the intermediate every week.</summary>
public sealed class CertificateTests
{
    private const SslPolicyErrors Untrusted = SslPolicyErrors.RemoteCertificateChainErrors;

    private static X509Certificate2 Authority(string name, X509Certificate2? issuer, ECDsa key)
    {
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        var (from, to) = (DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        if (issuer is null) return request.CreateSelfSigned(from, to);
        using var signed = request.Create(issuer, from, to.AddDays(-1), RandomNumberGenerator.GetBytes(8));
        return signed.CopyWithPrivateKey(key);
    }

    /// <summary>What the server sends in one week: a new intermediate, and a leaf signed by it.</summary>
    private static (X509Certificate2 Leaf, X509Certificate2Collection Sent) Week(X509Certificate2 root)
    {
        var intermediate = Authority("Test Intermediate", root, ECDsa.Create(ECCurve.NamedCurves.nistP256));
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=attic.local", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        var leaf = request.Create(intermediate, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(12), RandomNumberGenerator.GetBytes(8));
        return (leaf, [leaf, X509CertificateLoader.LoadCertificate(intermediate.RawData)]);
    }

    private static X509Certificate2 Root() => Authority("Test Root", null, ECDsa.Create(ECCurve.NamedCurves.nistP256));

    [Fact]
    public void TheRootOutlastsTheWeeklyIntermediate()
    {
        using var root = Root();
        var shared = Convert.ToBase64String(root.RawData);
        for (var week = 0; week < 2; week++)
        {
            var (leaf, sent) = Week(root);
            Assert.True(CertificateTrust.LeadsTo(shared, leaf, sent, Untrusted));
        }
    }

    [Fact]
    public void AnotherRootOrHostIsRefused()
    {
        using var root = Root();
        using var other = Root();
        var shared = Convert.ToBase64String(root.RawData);
        var (leaf, sent) = Week(root);
        Assert.False(CertificateTrust.LeadsTo(Convert.ToBase64String(other.RawData), leaf, sent, Untrusted));
        Assert.False(CertificateTrust.LeadsTo(shared, leaf, sent, Untrusted | SslPolicyErrors.RemoteCertificateNameMismatch));
        Assert.False(CertificateTrust.LeadsTo("nonsense", leaf, sent, Untrusted));
    }

    [Fact]
    public void TheAccountTakesTheRootTheServerShares()
    {
        using var root = Root();
        var shared = Convert.ToBase64String(root.RawData);
        var user = new UserDTO(Guid.NewGuid(), "sam", "Sam", null, "member", null, 0, true, "active", null, null);
        var account = new ServerAccount(Guid.NewGuid(), "Attic", null, null, "stale", Guid.NewGuid(), user);
        Assert.Equal(new CertificateTrust.Policy.Pinned("stale"), account.HomeTrust);
        var info = new ServerInfo(account.ServerID, "Attic", "0.2.9", 1, null, null, true, false, null, LanRootCertificate: shared);
        account = account.With(info);
        Assert.Equal(new CertificateTrust.Policy.Anchored(shared), account.HomeTrust);
        Assert.Equal(CertificateTrust.PinOf(root), account.CertificatePin);
        // It's kept across restarts, and an older or odd answer doesn't lose it.
        account = AtticJson.Decode<ServerAccount>(AtticJson.Encode(account)).With(info with { LanRootCertificate = "nonsense" });
        Assert.Equal(new CertificateTrust.Policy.Anchored(shared), account.HomeTrust);
    }
}
