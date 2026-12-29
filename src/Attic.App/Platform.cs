using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Attic.Core;
using Attic.Core.Client;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.ApplicationModel;
using Windows.Devices.Enumeration;

namespace Attic.App;

/// <summary>The refresh token, encrypted so only this Windows user can read it.</summary>
public sealed class DpapiVault(string directory) : ITokenVault
{
    private readonly string path = Path.Combine(directory, "token");

    public string? Read() => File.Exists(path)
        ? Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser))
        : null;

    public void Write(string token)
    {
        Directory.CreateDirectory(directory);
        var temporary = path + ".new";
        File.WriteAllBytes(temporary, ProtectedData.Protect(Encoding.UTF8.GetBytes(token), null, DataProtectionScope.CurrentUser));
        File.Move(temporary, path, overwrite: true);
    }

    public void Clear() => File.Delete(path);
}

/// <summary>Looks for Attic servers on this network, which announce themselves as _attic._tcp.</summary>
public sealed class ServerDiscovery : IDisposable
{
    private const string HostName = "System.Devices.Dnssd.HostName";
    private const string Port = "System.Devices.Dnssd.PortNumber";
    private const string Text = "System.Devices.Dnssd.TextAttributes";
    // The protocol ID is Windows' own for DNS service discovery.
    private const string Query = "System.Devices.AepService.ProtocolId:={4526e8c1-8aac-4153-9b16-55e86ada0e54}"
        + " AND System.Devices.Dnssd.Domain:=\"local\" AND System.Devices.Dnssd.ServiceName:=\"_attic._tcp\"";

    private readonly DeviceWatcher watcher = DeviceInformation.CreateWatcher(Query, [HostName, Port, Text], DeviceInformationKind.AssociationEndpointService);

    /// <summary>Raised on a background thread, perhaps more than once for a server.</summary>
    public event Action<ServerProbe>? Found;

    public void Start()
    {
        watcher.Added += (_, device) => _ = ConsiderAsync(device.Properties);
        // Details can follow the first announcement.
        watcher.Updated += (_, device) => _ = ConsiderAsync(device.Properties);
        watcher.Start();
    }

    private async Task ConsiderAsync(IReadOnlyDictionary<string, object> details)
    {
        var addresses = new List<Uri>();
        // The server's own name and HTTPS port first: that's what its certificate covers.
        if (details.GetValueOrDefault(HostName) is string host && details.GetValueOrDefault(Port) is { } port)
            addresses.Add(new Uri($"https://{host.TrimEnd('.')}:{port}"));
        if (details.GetValueOrDefault(Text) is string[] text && text.FirstOrDefault(entry => entry.StartsWith("url=")) is { } url
            && Uri.TryCreate(url[4..], UriKind.Absolute, out var address) && address.Scheme is "http" or "https") addresses.Add(address);
        foreach (var candidate in addresses)
        {
            try
            {
                Found?.Invoke(await SignIn.ProbeAsync(candidate));
                return;
            }
            catch (Exception error) when (error is HttpRequestException or AtticException) { }
        }
    }

    public void Dispose()
    {
        if (watcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted) watcher.Stop();
    }
}

/// <summary>Whether Attic opens when the person signs in to Windows.</summary>
public static class LoginItem
{
    private static async Task<StartupTask> TaskAsync() => await StartupTask.GetAsync("AtticStartup");

    public static async Task<bool> IsOnAsync() =>
        (await TaskAsync()).State is StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy;

    /// <summary>False when Windows won't: the person turned it off in Task Manager, and only they can turn it on.</summary>
    public static async Task<bool> SetAsync(bool on)
    {
        var task = await TaskAsync();
        if (on) await task.RequestEnableAsync();
        else task.Disable();
        return await IsOnAsync() == on;
    }
}

/// <summary>A yes-or-no question that needs no window of its own to show in.</summary>
public static partial class Question
{
    [LibraryImport("user32.dll", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBox(nint owner, string text, string caption, uint type);

    public static Task<bool> AskAsync(string title, string text) => Task.Run(() =>
        // Yes and No, a warning, No by default, in front of everything.
        MessageBox(0, text, title, 0x4 | 0x30 | 0x100 | 0x10000 | 0x40000) == 6);
}

public static partial class WindowExtensions
{
    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(nint window);

    public static double Scale(this Window window) => GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(window)) / 96.0;

    /// <summary>Sizes a window in the units XAML uses, and centers it.</summary>
    public static void Center(this Window window, int width, int height)
    {
        var (w, h) = ((int)(width * window.Scale()), (int)(height * window.Scale()));
        var area = DisplayArea.GetFromWindowId(window.AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        window.AppWindow.MoveAndResize(new(area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2, w, h));
    }
}

public static class Format
{
    /// <summary>"2.4 MB", counted the way Explorer does.</summary>
    public static string Size(long bytes)
    {
        string[] units = ["bytes", "KB", "MB", "GB", "TB", "PB"];
        double value = bytes;
        var unit = 0;
        for (; value >= 1024 && unit < units.Length - 1; unit++) value /= 1024;
        return unit == 0 ? $"{bytes} bytes" : $"{value:0.#} {units[unit]}";
    }

    public static string Ago(DateTimeOffset at) => (DateTimeOffset.Now - at) switch
    {
        { TotalSeconds: < 60 } => "Just now",
        { TotalMinutes: < 60 } span => $"{(int)span.TotalMinutes} min ago",
        { TotalHours: < 24 } span => $"{(int)span.TotalHours} hr ago",
        _ => at.LocalDateTime.ToString("d"),
    };
}
