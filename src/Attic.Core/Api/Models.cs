using System.Text.Json.Serialization;

namespace Attic.Core.Api;

// The wire models from attic-api (Sources/AtticAPI). Property names become camelCase JSON, so
// ParentID is "parentID" and LanURL is "lanURL", as Swift writes them. Values a newer server
// may add to (platforms, providers, notification kinds, error codes) stay strings, so an
// unknown one never fails a whole response.

[JsonConverter(typeof(JsonStringEnumConverter<ItemKind>))]
public enum ItemKind
{
    [JsonStringEnumMemberName("file")] File,
    [JsonStringEnumMemberName("folder")] Folder,
    [JsonStringEnumMemberName("symlink")] Symlink,
}

public sealed record ItemCapabilities(bool CanRead, bool CanWrite, bool CanRename, bool CanDelete, bool CanShare)
{
    public static readonly ItemCapabilities All = new(true, true, true, true, true);
    public static readonly ItemCapabilities ReadOnly = new(true, false, false, false, false);
}

/// <summary>One file or folder. ID never changes on rename or move. ContentVersion changes when
/// bytes change, MetadataVersion on rename or move. A shared folder's root reports the caller's
/// root as its parent, but keeps its own SpaceID.</summary>
public sealed record ItemDTO(
    Guid ID,
    Guid? ParentID,
    Guid SpaceID,
    string Name,
    ItemKind Kind,
    long Size,
    long ContentVersion,
    long MetadataVersion,
    string? ContentHash,
    DateTimeOffset CreatedAt,
    DateTimeOffset ModifiedAt,
    ItemCapabilities Capabilities,
    bool IsShared,
    bool HasActiveLink,
    string? Snippet = null,
    bool? IsStarred = null);

public sealed record ChildrenPage(IReadOnlyList<ItemDTO> Items, string? NextCursor);
public sealed record CreateFolderRequest(Guid ParentID, string Name);
public sealed record UpdateItemRequest(string? Name = null, Guid? ParentID = null, long? BaseMetadataVersion = null);
public sealed record VersionDTO(long ContentVersion, long Size, string? ContentHash, DateTimeOffset CreatedAt);
public sealed record TrashEntryDTO(Guid ID, string Name, ItemKind Kind, long Size, Guid? OriginalParentID, DateTimeOffset DeletedAt);

// Sync

public sealed record ChangesResponse(IReadOnlyList<ItemDTO> Items, IReadOnlyList<Guid> DeletedIDs, long Anchor, bool HasMore);
public sealed record ChangesWaitResponse(bool Changed, long Anchor);

/// <summary>Set either ItemID, or ParentID and Name. Sha256 is lowercase hex of the whole file.</summary>
public sealed record CreateUploadRequest(
    long Size, string Sha256, Guid? ItemID = null, Guid? ParentID = null, string? Name = null, long? BaseContentVersion = null);

public sealed record UploadSessionDTO(Guid ID, int ChunkSize, int ChunkCount, IReadOnlyList<int> ReceivedChunks, DateTimeOffset ExpiresAt);

// Errors

public static class ApiErrorCode
{
    public const string BadRequest = "bad_request";
    public const string InvalidName = "invalid_name";
    public const string NameTaken = "name_taken";
    public const string NotAuthenticated = "not_authenticated";
    public const string TwoFactorRequired = "two_factor_required";
    public const string IdentityNotLinked = "identity_not_linked";
    public const string Forbidden = "forbidden";
    public const string NotFound = "not_found";
    public const string VersionConflict = "version_conflict";
    public const string AnchorExpired = "anchor_expired";
    public const string QuotaExceeded = "quota_exceeded";
    public const string VolumeFull = "volume_full";
    public const string HashMismatch = "hash_mismatch";
    public const string UploadIncomplete = "upload_incomplete";
    public const string RateLimited = "rate_limited";
    public const string LinksDisabled = "links_disabled";
    public const string PasswordRequired = "password_required";
    public const string InternalError = "internal_error";
}

public sealed record ApiErrorBody(string Error, string Reason, ItemDTO? Item = null);

// Accounts

public sealed record PersonDTO(Guid ID, string Username, string DisplayName);

public sealed record UserDTO(
    Guid ID,
    string Username,
    string DisplayName,
    string? Email,
    string Role,
    long? QuotaBytes,
    long UsedBytes,
    bool CanSharePublic,
    string Status,
    Guid? RootItemID,
    DateTimeOffset? LastSeenAt,
    long? AvailableBytes = null)
{
    [JsonIgnore] public bool IsAdmin => Role is "admin" or "owner";

    /// <summary>Used plus what's still available, so someone without a quota sees the server's disk.</summary>
    [JsonIgnore] public long? StorageTotalBytes => AvailableBytes is { } left ? UsedBytes + Math.Max(0, left) : QuotaBytes;

    [JsonIgnore] public double? StorageFraction => StorageTotalBytes is > 0 and { } total ? Math.Min(1, (double)UsedBytes / total) : null;
}

/// <summary>The server knows macOS, iOS, web, mcp and other. A platform it doesn't know fails
/// sign-in, so Windows says "other" until attic-api adds it (see docs/pc-brief.md).</summary>
public static class DevicePlatform
{
    public const string Current = "other";
}

public sealed record DeviceDTO(Guid ID, string Name, string Platform, DateTimeOffset CreatedAt, DateTimeOffset? LastSeenAt, bool IsCurrent);
public sealed record LoginRequest(string Username, string Password, string DeviceName, string Platform, string? TotpCode = null);
public sealed record RedeemInviteRequest(string Code, string Password, string DeviceName, string Platform);
public sealed record RefreshRequest(string RefreshToken);
public sealed record ExchangeCodeRequest(string Code, string CodeVerifier, string DeviceName, string Platform, string? TotpCode = null);
public sealed record TokenResponse(string AccessToken, int ExpiresIn, string RefreshToken, Guid DeviceID, UserDTO User);

// Sharing

public static class ShareLinkKind
{
    public const string Public = "public";
    public const string Private = "private";
}

/// <summary>ExpiresInDays: null uses the person's default, 0 means never.</summary>
public sealed record CreateShareLinkRequest(
    string Kind,
    string? Password = null,
    int? ExpiresInDays = null,
    bool RequireSignIn = false,
    bool AllowDownload = true,
    int? MaxDownloads = null,
    bool? IsFileRequest = null);

public sealed record ShareLinkDTO(
    Guid ID,
    string Token,
    Uri Url,
    Guid ItemID,
    string ItemName,
    string Kind,
    string CreatedBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ExpiresAt,
    bool HasPassword,
    bool RequireSignIn,
    bool AllowDownload,
    int DownloadCount,
    DateTimeOffset? RevokedAt,
    bool IsHomeOnly,
    int? MaxDownloads = null,
    int? ViewCount = null,
    DateTimeOffset? LastViewedAt = null,
    string? LastViewedCountry = null,
    bool? IsFileRequest = null,
    int? UploadCount = null);

public sealed record LinkPreferencesDTO(int PublicLinkExpiryDays, int MaxLinkExpiryDays)
{
    public static readonly int[] Choices = [30, 60, 90, 0];

    /// <summary>Whether the admin's limit allows a choice; 0 days means never.</summary>
    public bool Allows(int days) => MaxLinkExpiryDays == 0 || (days > 0 && days <= MaxLinkExpiryDays);
}

public sealed record UpdateLinkPreferencesRequest(int PublicLinkExpiryDays);

public static class SpaceRole
{
    public const string Viewer = "viewer";
    public const string Editor = "editor";
}

public sealed record SpaceMemberDTO(Guid UserID, string Username, string DisplayName, string Role, bool IsOwner);
public sealed record ShareFolderRequest(string Username, string Role);
public sealed record SharingInfoDTO(Guid? SpaceID, IReadOnlyList<SpaceMemberDTO> Members, IReadOnlyList<ShareLinkDTO> Links, bool? CanInvite = null);

// Comments and notifications

public sealed record CommentDTO(Guid ID, Guid ItemID, string AuthorName, string AuthorUsername, string Body, DateTimeOffset CreatedAt, bool CanDelete);
public sealed record CreateCommentRequest(string Body);

public static class NotificationKind
{
    public const string Added = "added";
    public const string Comment = "comment";
    public const string Mention = "mention";
    public const string FileRequest = "file-request";
}

public sealed record NotificationDTO(
    Guid ID,
    string Kind,
    string Text,
    Guid? ItemID,
    string? ItemName,
    string? ActorName,
    int Count,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ReadAt,
    string? ItemPath = null);

public sealed record NotificationsPage(IReadOnlyList<NotificationDTO> Notifications, int UnreadCount);
public sealed record ReadNotificationsRequest(IReadOnlyList<Guid>? Ids = null);

// Storage

public sealed record StorageCategory(string Kind, long Bytes, int Count);
public sealed record StorageFile(ItemDTO Item, string Folder);
public sealed record DuplicateGroup(IReadOnlyList<StorageFile> Files);

public sealed record SpaceReport(
    long UsedBytes,
    long? QuotaBytes,
    IReadOnlyList<StorageCategory> Categories,
    long VersionsBytes,
    long TrashBytes,
    IReadOnlyList<StorageFile> Largest,
    IReadOnlyList<DuplicateGroup> Duplicates,
    IReadOnlyList<StorageFile> OldVideos);

// Server

public static class ServerFeature
{
    public const string Notifications = "notifications";
    public const string Comments = "comments";
    public const string FileRequests = "file-requests";
    public const string ItemIndex = "item-index";
    public const string StorageReport = "storage-report";
    public const string Updates = "updates";
}

public sealed record ServerRelease(string Version, Uri? Url = null, DateTimeOffset? PublishedAt = null)
{
    public const string UpdatePagePath = "server/update";
}

public sealed record ServerInfo(
    Guid ServerID,
    string Name,
    string Version,
    int ApiVersion,
    Uri? LanURL,
    Uri? RemoteURL,
    bool PublicLinksEnabled,
    bool McpEnabled,
    string? LanCertificatePin,
    IReadOnlyList<string>? SignInProviders = null,
    Uri? LanSecureURL = null,
    bool? Passkeys = null,
    IReadOnlyList<string>? Features = null,
    ServerRelease? LatestRelease = null,
    // The root (DER, base64) behind LanSecureURL's certificate. Missing before server 0.2.9.
    string? LanRootCertificate = null);
