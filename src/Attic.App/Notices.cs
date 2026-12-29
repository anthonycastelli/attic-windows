using Attic.Core;
using Attic.Core.Activity;
using Attic.Core.Api;
using Attic.Core.Client;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

namespace Attic.App;

/// <summary>Turns Activity on the server into Windows notifications, and says when Attic or its
/// server has an update.</summary>
public sealed class Notices(AppModel model)
{
    private const string Group = "activity";
    /// <summary>The most shown one by one; a bigger batch becomes one.</summary>
    private const int MaxSeparate = 4;
    private static readonly TimeSpan UpdateInterval = TimeSpan.FromHours(6);

    private readonly SemaphoreSlim checking = new(1, 1);
    private CancellationTokenSource? stopping;
    private AtticClient? client;

    public void Start(AtticClient client)
    {
        Stop();
        this.client = client;
        stopping = new CancellationTokenSource();
        _ = RunAsync(stopping.Token);
    }

    public void Stop()
    {
        stopping?.Cancel();
        stopping = null;
        client = null;
    }

    /// <summary>Files changed: look now, not in a minute.</summary>
    public void CheckSoon() => _ = CheckAsync();

    private async Task RunAsync(CancellationToken cancel)
    {
        var updatesChecked = DateTime.MinValue;
        try
        {
            while (true)
            {
                await CheckAsync();
                if (DateTime.UtcNow - updatesChecked > UpdateInterval)
                {
                    updatesChecked = DateTime.UtcNow;
                    await CheckUpdatesAsync(cancel);
                }
                await Task.Delay(TimeSpan.FromMinutes(1), cancel);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task CheckAsync()
    {
        if (client is not { } current || !current.Account.Supports(ServerFeature.Notifications) || !await checking.WaitAsync(0)) return;
        try
        {
            var page = await current.NotificationsAsync();
            if (client != current) return;
            var settings = model.Settings;
            var digest = ActivityDigest.From(page, settings.Get<Dictionary<Guid, int>>("seenActivity"));
            // Types that are off are remembered too, so turning one on doesn't announce old news.
            settings.Set("seenActivity", digest.Seen);
            // Read on another device: gone from here as well.
            foreach (var id in digest.Read) await AppNotificationManager.Default.RemoveByTagAndGroupAsync(Tag(id), Group);
            Post(digest.Fresh.Where(note => NotificationType.Shows(note.Kind, settings)).ToList());
        }
        catch (AtticException) { }
        finally
        {
            checking.Release();
        }
    }

    // A tag holds 64 characters at most.
    private static string Tag(Guid id) => id.ToString("N");

    private void Post(List<NotificationDTO> fresh)
    {
        if (fresh.Count == 0) return;
        if (fresh.Count > MaxSeparate)
        {
            var names = string.Join(", ", fresh.Select(note => note.ActorName).OfType<string>().Distinct().Take(3));
            Show($"{fresh.Count} new in Activity" + (names.Length > 0 ? $", from {names}." : "."), "summary", "activity",
                NotificationType.Sounds(fresh.Select(note => note.Kind), model.Settings));
            return;
        }
        // Oldest first, so the newest ends up on top.
        foreach (var note in Enumerable.Reverse(fresh))
            Show(note.Text, Tag(note.ID), "activity", NotificationType.Sounds([note.Kind], model.Settings));
    }

    private static void Show(string text, string tag, string page, bool sound)
    {
        var builder = new AppNotificationBuilder().AddText(text).AddArgument("page", page);
        if (!sound) builder.MuteAudio();
        var notification = builder.BuildNotification();
        // The same tag replaces an earlier one, as when a burst grows.
        (notification.Tag, notification.Group) = (tag, Group);
        AppNotificationManager.Default.Show(notification);
    }

    /// <summary>A notification was clicked: its page on the web shows the rest.</summary>
    public static void Open(IDictionary<string, string> arguments)
    {
        if (!arguments.TryGetValue("page", out var page)) return;
        if (page == "release") AppModel.Open($"https://github.com/{AppReleases.Repository}/releases/latest");
        else App.Model.OpenWeb(page);
    }

    private async Task CheckUpdatesAsync(CancellationToken cancel)
    {
        var release = await AppReleases.NewerAsync(cancel);
        App.Dispatcher.TryEnqueue(() => model.AppUpdate = release);
        if (release is not null) Once("appUpdate", release.Version, $"Attic {release.Version} is available.", "release");
        if (client?.Account.ServerUpdate is { } server)
            Once("serverUpdate", server.Version, $"Your server can update to {server.Version}.", ServerRelease.UpdatePagePath);
    }

    /// <summary>One notification per version.</summary>
    private void Once(string key, string version, string text, string page)
    {
        if (!NotificationType.Updates.IsOn(model.Settings) || model.Settings.Get<string>("told." + key) == version) return;
        model.Settings.Set("told." + key, version);
        Show(text, key, page, sound: false);
    }
}
