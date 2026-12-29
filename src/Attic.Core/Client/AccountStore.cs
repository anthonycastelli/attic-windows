using System.Text.Json.Serialization;
using Attic.Core.Api;

namespace Attic.Core.Client;

/// <summary>The server this device is signed in to, and who as. The refresh token lives in the
/// token vault, never here.</summary>
public sealed record ServerAccount(
    Guid ServerID,
    string ServerName,
    Uri? LanURL,
    Uri? RemoteURL,
    string? CertificatePin,
    Guid DeviceID,
    UserDTO User,
    Uri? HomeWebURL = null,
    IReadOnlyList<string>? Features = null,
    string? ServerVersion = null,
    ServerRelease? LatestServerRelease = null,
    string? RootCertificate = null)
{
    /// <summary>The address to open in a browser: the public one, or the home one browsers use.</summary>
    [JsonIgnore] public Uri? WebURL => RemoteURL ?? HomeWebURL ?? LanURL;

    /// <summary>How to check the home address's certificate: by the root once the server has shared it.</summary>
    [JsonIgnore]
    public CertificateTrust.Policy HomeTrust =>
        RootCertificate is { } root ? new CertificateTrust.Policy.Anchored(root)
        : CertificatePin is { } pin ? new CertificateTrust.Policy.Pinned(pin)
        : new CertificateTrust.Policy.System();

    public bool Supports(string feature) => Features?.Contains(feature) ?? false;

    [JsonIgnore]
    public ServerRelease? ServerUpdate =>
        User.IsAdmin && LatestServerRelease is { } latest && ServerVersion is { } version && ReleaseVersion.IsNewer(latest.Version, version)
            ? latest : null;

    /// <summary>Takes in what the server reports about itself now: addresses and pin can change.</summary>
    public ServerAccount With(ServerInfo info)
    {
        var rootPin = CertificateTrust.PinOfRoot(info.LanRootCertificate);
        return this with
        {
            ServerName = info.Name,
            LanURL = info.LanSecureURL ?? info.LanURL ?? LanURL,
            HomeWebURL = info.LanURL ?? HomeWebURL,
            RemoteURL = info.RemoteURL,
            CertificatePin = rootPin ?? info.LanCertificatePin ?? CertificatePin,
            RootCertificate = rootPin is null ? RootCertificate : info.LanRootCertificate,
            Features = info.Features,
            ServerVersion = info.Version,
            LatestServerRelease = info.LatestRelease,
        };
    }
}

/// <summary>Where the refresh token is kept: encrypted for this Windows user (see DpapiVault).
/// Read throws when the vault can't be read right now, which is no reason to sign out.</summary>
public interface ITokenVault
{
    string? Read();
    void Write(string token);
    void Clear();
}

public sealed class AccountStore(string directory, ITokenVault vault)
{
    private readonly string path = Path.Combine(directory, "account.json");
    private readonly Lock gate = new();

    public ITokenVault Vault { get; } = vault;

    public ServerAccount? Load()
    {
        lock (gate)
        {
            try { return File.Exists(path) ? AtticJson.Decode<ServerAccount>(File.ReadAllBytes(path)) : null; }
            catch (System.Text.Json.JsonException) { return null; }
        }
    }

    public void Save(ServerAccount account)
    {
        lock (gate)
        {
            Directory.CreateDirectory(directory);
            var temporary = path + ".new";
            File.WriteAllBytes(temporary, AtticJson.Encode(account));
            File.Move(temporary, path, overwrite: true);
        }
    }

    public void SignOut()
    {
        lock (gate)
        {
            Vault.Clear();
            File.Delete(path);
        }
    }
}
