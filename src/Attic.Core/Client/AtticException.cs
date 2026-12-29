using Attic.Core.Api;

namespace Attic.Core.Client;

public enum AtticFailure
{
    /// <summary>The server answered with one of the shared error codes.</summary>
    Api,
    NotSignedIn,
    /// <summary>Neither the home nor the public address answered.</summary>
    Offline,
    /// <summary>An address answered, but as another Attic server.</summary>
    DifferentServer,
    InvalidResponse,
}

public sealed class AtticException(AtticFailure failure, string message, string? code = null, ItemDTO? item = null, int status = 0, Exception? inner = null)
    : Exception(message, inner)
{
    public AtticFailure Failure { get; } = failure;
    /// <summary>One of <see cref="ApiErrorCode"/>, when the server sent one.</summary>
    public string? Code { get; } = code;
    /// <summary>The server's item, with a version conflict or a taken name.</summary>
    public ItemDTO? Item { get; } = item;
    public int Status { get; } = status;

    public bool NeedsSignIn => Failure is AtticFailure.NotSignedIn or AtticFailure.DifferentServer;

    /// <summary>Worth trying again later without anyone doing anything.</summary>
    public bool IsTemporary =>
        Failure is AtticFailure.Offline or AtticFailure.InvalidResponse
        || Code is ApiErrorCode.RateLimited or ApiErrorCode.InternalError or ApiErrorCode.HashMismatch or ApiErrorCode.UploadIncomplete;

    public static AtticException Offline(Exception? inner = null) =>
        new(AtticFailure.Offline, "Can't reach your Attic server.", inner: inner);

    public static AtticException NotSignedIn() => new(AtticFailure.NotSignedIn, "This device is signed out of Attic.");

    public static AtticException DifferentServer(string host) => new(AtticFailure.DifferentServer,
        $"A different Attic server is answering at {host}. If your server was reset or reinstalled, sign in again.");

    public static AtticException Invalid(int status) =>
        new(AtticFailure.InvalidResponse, $"The server sent an answer Attic didn't understand ({status}).", status: status);

    public static AtticException From(byte[] data, int status)
    {
        try
        {
            var body = AtticJson.Decode<ApiErrorBody>(data);
            if (body.Error is not null) return new(AtticFailure.Api, body.Reason, body.Error, body.Item, status);
        }
        catch (System.Text.Json.JsonException) { }
        return Invalid(status);
    }
}
