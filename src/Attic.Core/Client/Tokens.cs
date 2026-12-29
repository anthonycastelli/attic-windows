using Attic.Core.Api;

namespace Attic.Core.Client;

/// <summary>The short-lived access token, refreshed with the rotating refresh token.
///
/// Each refresh replaces the refresh token, so only the app may refresh: anything else that
/// needs the server (the Explorer menu) asks the app over its pipe.</summary>
internal sealed class Tokens(ITokenVault vault)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private string? accessToken;
    private DateTime expiresAt;

    public void Set(TokenResponse response)
    {
        accessToken = response.AccessToken;
        expiresAt = DateTime.UtcNow.AddSeconds(response.ExpiresIn);
    }

    public void Clear() => accessToken = null;

    /// <summary>A token good for at least another minute. <paramref name="refused"/> is one the
    /// server just turned down.</summary>
    public async Task<string> GetAsync(Func<string, Task<TokenResponse>> refresh, string? refused = null, CancellationToken cancel = default)
    {
        if (Usable(refused) is { } ready) return ready;
        await gate.WaitAsync(cancel);
        try
        {
            // Someone else may have refreshed while this waited.
            if (Usable(refused) is { } renewed) return renewed;
            var token = vault.Read() ?? throw AtticException.NotSignedIn();
            var response = await refresh(token);
            vault.Write(response.RefreshToken);
            Set(response);
            return response.AccessToken;
        }
        finally
        {
            gate.Release();
        }
    }

    private string? Usable(string? refused) =>
        accessToken is { } token && token != refused && expiresAt - DateTime.UtcNow > TimeSpan.FromMinutes(1) ? token : null;
}
