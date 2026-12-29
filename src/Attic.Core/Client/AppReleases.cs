using System.Text.Json;
using Attic.Core.Api;

namespace Attic.Core.Client;

public sealed record AppRelease(string Version, Uri Page);

/// <summary>Reads the newest release of this app from GitHub.</summary>
public static class AppReleases
{
    public const string Repository = "anthonycastelli/attic-windows";

    /// <summary>The newest release if it's newer than this app, or null.</summary>
    public static async Task<AppRelease?> NewerAsync(CancellationToken cancel = default)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"Attic/{AppVersion.Current} (Windows)");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        try
        {
            using var response = await http.GetAsync($"https://api.github.com/repos/{Repository}/releases/latest", cancel);
            // 404 until the first release.
            if (!response.IsSuccessStatusCode) return null;
            using var release = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancel));
            var version = ReleaseVersion.Parse(release.RootElement.GetProperty("tag_name").GetString() ?? "")?.ToString();
            var page = release.RootElement.GetProperty("html_url").GetString();
            return version is not null && page is not null && ReleaseVersion.IsNewer(version, AppVersion.Current)
                ? new AppRelease(version, new Uri(page)) : null;
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException or KeyNotFoundException)
        {
            return null;
        }
    }
}
