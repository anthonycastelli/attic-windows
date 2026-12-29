namespace Attic.Core.Api;

/// <summary>Every path the app calls, relative to the server's base address. Mirrors
/// Endpoints.swift in attic-api.</summary>
public static class Endpoint
{
    private const string V1 = "api/v1/";

    public const string ServerInfo = V1 + "server-info";
    public const string Login = V1 + "auth/login";
    public const string Refresh = V1 + "auth/refresh";
    public const string Logout = V1 + "auth/logout";
    public const string RedeemInvite = V1 + "auth/redeem-invite";
    public const string ExchangeCode = V1 + "auth/exchange";

    public const string Me = V1 + "me";
    public const string People = V1 + "people";
    public const string MyDevices = V1 + "me/devices";
    public const string MyLinkPreferences = V1 + "me/link-preferences";
    public const string MyStorage = V1 + "me/storage";
    public static string MyDevice(Guid id) => $"{MyDevices}/{id}";

    public const string Items = V1 + "items";
    public const string ItemIndex = V1 + "index";
    public const string Search = V1 + "search";
    public static string Item(Guid id) => $"{Items}/{id}";
    public static string Children(Guid id) => $"{Items}/{id}/children";
    public static string Content(Guid id) => $"{Items}/{id}/content";
    public static string Versions(Guid id) => $"{Items}/{id}/versions";
    public static string RestoreVersion(Guid id, long version) => $"{Items}/{id}/versions/{version}/restore";
    public static string Thumbnail(Guid id) => $"{Items}/{id}/thumbnail";
    public static string Comments(Guid id) => $"{Items}/{id}/comments";
    public static string ItemLinks(Guid id) => $"{Items}/{id}/links";
    public static string ItemSharing(Guid id) => $"{Items}/{id}/sharing";
    public static string ShareFolder(Guid id) => $"{Items}/{id}/share";

    public const string Changes = V1 + "changes";
    public const string ChangesWait = V1 + "changes/wait";

    public const string Uploads = V1 + "uploads";
    public static string Upload(Guid id) => $"{Uploads}/{id}";
    public static string UploadChunk(Guid id, int index) => $"{Uploads}/{id}/chunks/{index}";
    public static string CommitUpload(Guid id) => $"{Uploads}/{id}/commit";

    public const string Links = V1 + "links";
    public static string Link(Guid id) => $"{Links}/{id}";
    public static string SpaceMember(Guid space, Guid user) => $"{V1}spaces/{space}/members/{user}";

    public const string Notifications = V1 + "notifications";
    public const string ReadNotifications = V1 + "notifications/read";

    /// <summary>The web page for an item, for View on Attic.</summary>
    public static string WebItem(Guid id) => $"item/{id}";
}
