using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Attic.Core.Activity;
using Attic.Core.Api;
using Attic.Core.Client;
using Attic.Core.Sync;

namespace Attic.Core.Tests;

public sealed class ClientTests
{
    [Fact]
    public void ItemsReadAsTheServerWritesThem()
    {
        const string json = """
            {"capabilities":{"canDelete":true,"canRead":true,"canRename":true,"canShare":false,"canWrite":true},
             "contentHash":"ab","contentVersion":3,"createdAt":"2026-12-12T17:22:58.455Z","hasActiveLink":false,
             "id":"6F9619FF-8B86-D011-B42D-00C04FC964FF","isShared":true,"kind":"file","metadataVersion":2,
             "modifiedAt":"2026-12-12T17:22:58Z","name":"Notes.txt","parentID":"7F9619FF-8B86-D011-B42D-00C04FC964FF",
             "size":12,"spaceID":"8F9619FF-8B86-D011-B42D-00C04FC964FF"}
            """;
        var item = AtticJson.Decode<ItemDTO>(Encoding.UTF8.GetBytes(json));
        Assert.Equal(ItemKind.File, item.Kind);
        Assert.Equal(455, item.CreatedAt.Millisecond);
        Assert.NotNull(item.ParentID);
        Assert.Null(item.IsStarred);
    }

    [Fact]
    public void RequestsUseTheServersNamesAndLeaveOutNulls()
    {
        var id = Guid.Parse("6f9619ff-8b86-d011-b42d-00c04fc964ff");
        var json = Encoding.UTF8.GetString(AtticJson.Encode(new CreateUploadRequest(5, "ab", ParentID: id, Name: "a")));
        Assert.Equal($$"""{"size":5,"sha256":"ab","parentID":"{{id}}","name":"a"}""", json);
        Assert.Contains("\"lanURL\"", Encoding.UTF8.GetString(AtticJson.Encode(
            new ServerInfo(id, "Attic", "0.2.9", 1, new Uri("http://nas.local:8080"), null, true, false, null))));
    }

    [Theory]
    [InlineData("https://attic.example.com/join/ABC", "https://attic.example.com/", "ABC")]
    [InlineData("attic://join?server=https%3A%2F%2Fnas.local%3A8443&code=XYZ", "https://nas.local:8443/", "XYZ")]
    public void InvitesAreRead(string text, string server, string code)
    {
        var invite = InviteLink.Parse(text)!;
        Assert.Equal(server, invite.Server.AbsoluteUri);
        Assert.Equal(code, invite.Code);
    }

    [Fact]
    public void AddressesNeedNoScheme()
    {
        Assert.Equal("https://nas.local:8443/", InviteLink.ServerAddress(" nas.local:8443 ")!.AbsoluteUri);
        Assert.Null(InviteLink.ServerAddress("file:///etc/passwd"));
        Assert.Null(InviteLink.ServerAddress(""));
    }

    [Fact]
    public void BrowserCallbacksAreRead()
    {
        Assert.Equal("abc", BrowserSignIn.ReadCallback(new Uri("attic://auth?code=abc"))?.Code);
        Assert.Equal("Not linked", BrowserSignIn.ReadCallback(new Uri("attic://auth?error=Not%20linked"))?.Error);
        Assert.Null(BrowserSignIn.ReadCallback(new Uri("attic://join?code=abc")));
    }

    [Fact]
    public void PinnedCertificatesMustMatchAndBeSound()
    {
        var pinned = new CertificateTrust.Policy.Pinned("AB");
        const SslPolicyErrors errors = SslPolicyErrors.RemoteCertificateChainErrors;
        const X509ChainStatusFlags untrusted = X509ChainStatusFlags.UntrustedRoot;
        Assert.True(CertificateTrust.Accepts(pinned, errors, ["cd", "ab"], untrusted));
        Assert.False(CertificateTrust.Accepts(pinned, errors, ["cd"], untrusted));
        Assert.False(CertificateTrust.Accepts(pinned, errors, ["ab"], untrusted | X509ChainStatusFlags.NotSignatureValid));
        Assert.False(CertificateTrust.Accepts(new CertificateTrust.Policy.System(), errors, ["ab"], untrusted));
    }

    [Theory]
    [InlineData("0.2.10", "0.2.9", true)]
    [InlineData("v1.0.0", "1.0.0-beta.10", true)]
    [InlineData("1.0.0-beta.10", "1.0.0-beta.2", true)]
    [InlineData("1.0", "1.0.0", false)]
    [InlineData("dev", "0.1.0", false)]
    public void VersionsCompare(string latest, string current, bool newer) =>
        Assert.Equal(newer, ReleaseVersion.IsNewer(latest, current));

    [Theory]
    [InlineData("a:b", "a：b")]
    [InlineData("CON", "CON_")]
    [InlineData("con.txt", "con_.txt")]
    [InlineData("Contract.txt", "Contract.txt")]
    [InlineData("end.", "end．")]
    public void NamesFitWindows(string name, string expected) => Assert.Equal(expected, ItemNames.ToLocal(name));

    [Fact]
    public void ConflictedCopiesKeepTheExtension()
    {
        Assert.Equal("Report (PC conflicted copy).docx", ItemNames.ConflictedCopy("Report.docx", "PC"));
        Assert.Equal(".env (PC conflicted copy)", ItemNames.ConflictedCopy(".env", "PC"));
    }

    [Fact]
    public void OnlyNewsIsAnnounced()
    {
        var note = new NotificationDTO(Guid.NewGuid(), NotificationKind.Added, "3 files", null, null, null, 3, DateTimeOffset.Now, null);
        var page = new NotificationsPage([note], 1);
        Assert.Empty(ActivityDigest.From(page, null).Fresh);
        Assert.Single(ActivityDigest.From(page, new() { [note.ID] = 2 }).Fresh);
        Assert.Empty(ActivityDigest.From(page, new() { [note.ID] = 3 }).Fresh);
    }
}
