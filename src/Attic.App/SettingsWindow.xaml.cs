using Attic.Core.Activity;
using Attic.Core.Api;
using Attic.Core.Client;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Attic.App;

public sealed partial class SettingsWindow : Window
{
    /// <summary>Set while filling in controls, so showing a value isn't taken for a change.</summary>
    private bool filling = true;

    public SettingsWindow()
    {
        InitializeComponent();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(Bar);
        Navigation.SelectedItem = GeneralItem;
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "Attic.ico"));
        this.Center(880, 640);
        Version.Text = $"Attic {AppVersion.Current}";
        FillNotifications();
        _ = FillAsync();
    }

    private static AppModel Model => App.Model;

    private void Pane_Chosen(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        var chosen = (args.SelectedItem as NavigationViewItem)?.Tag as string;
        foreach (var pane in new[] { General, Account, Notifications, Sync, Network, Admin })
            pane.Visibility = pane.Name == chosen ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task FillAsync()
    {
        filling = true;
        OpenAtLogin.IsOn = await LoginItem.IsOnAsync();
        Pause.IsOn = Model.IsPaused;
        FolderPath.Text = $"Attic folder: {Model.Folder}";
        FillIssues();
        if (Model.Account is not { } account) return;

        AdminItem.Visibility = account.User.IsAdmin ? Visibility.Visible : Visibility.Collapsed;
        PersonName.Text = account.User.DisplayName;
        PersonDetail.Text = $"{account.User.Username} · {account.ServerName}";
        NowUsing.Text = $"Now using: {Model.Route.Label}" + (Model.Route.BaseURL is { } url ? $" · {url.Host}" : "");
        HomeAddress.Text = $"Home address: {account.LanURL?.Host ?? "None"}";
        AwayAddress.Text = $"Away from home: {account.RemoteURL?.Host ?? "Not set up"}";
        Certificate.Text = $"Server certificate: {(account.CertificatePin is { } pin ? CertificateTrust.DisplayFingerprint(pin) : "Verified")}";
        filling = false;

        if (Model.Client is not { } client) return;
        try
        {
            FillLinkExpiry(await client.LinkPreferencesAsync());
            FillDevices(await client.DevicesAsync());
        }
        catch (AtticException) { /* Offline: the rest still works. */ }
    }

    // General

    private async void OpenAtLogin_Toggled(object sender, RoutedEventArgs e)
    {
        if (filling) return;
        var worked = await LoginItem.SetAsync(OpenAtLogin.IsOn);
        LoginNote.Visibility = worked ? Visibility.Collapsed : Visibility.Visible;
        if (worked) return;
        filling = true;
        OpenAtLogin.IsOn = !OpenAtLogin.IsOn;
        filling = false;
    }

    // Account

    private void FillLinkExpiry(LinkPreferencesDTO preferences)
    {
        filling = true;
        LinkExpiry.Items.Clear();
        foreach (var days in LinkPreferencesDTO.Choices)
        {
            LinkExpiry.Items.Add(new ComboBoxItem
            {
                Content = days == 0 ? "Until I remove them" : $"{days} days", Tag = days, IsEnabled = preferences.Allows(days),
                IsSelected = days == preferences.PublicLinkExpiryDays,
            });
        }
        filling = false;
    }

    private async void LinkExpiry_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (filling || (LinkExpiry.SelectedItem as ComboBoxItem)?.Tag is not int days || Model.Client is not { } client) return;
        try { await client.SetPublicLinkExpiryAsync(days); }
        catch (AtticException) { await FillAsync(); }
    }

    private void FillDevices(IEnumerable<DeviceDTO> devices)
    {
        Devices.Children.Clear();
        foreach (var device in devices)
        {
            var row = new Grid { ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } } };
            row.Children.Add(TwoLines(device.Name, device.IsCurrent ? "This PC"
                : device.LastSeenAt is { } seen ? $"Last used {Format.Ago(seen)}" : "Never used"));
            if (!device.IsCurrent)
            {
                var button = new Button { Content = "Sign Out…" };
                Grid.SetColumn(button, 1);
                button.Click += async (_, _) =>
                {
                    if (Model.Client is not { } client || !await Question.AskAsync($"Sign out {device.Name}?",
                        "It stops syncing until someone signs in on it again.")) return;
                    try
                    {
                        await client.SignOutDeviceAsync(device.ID);
                        Devices.Children.Remove(row);
                    }
                    catch (AtticException) { }
                };
                row.Children.Add(button);
            }
            Devices.Children.Add(row);
        }
    }

    private static StackPanel TwoLines(string title, string detail) => new()
    {
        Children =
        {
            new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap },
            new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap, Opacity = 0.7, FontSize = 12 },
        },
    };

    private void Storage_Click(object sender, RoutedEventArgs e) => Model.OpenWeb("storage");
    private void WebAccount_Click(object sender, RoutedEventArgs e) => Model.OpenWeb("account");

    private async void SignOut_Click(object sender, RoutedEventArgs e)
    {
        await TrayWindow.ConfirmSignOutAsync();
        if (!Model.IsSignedIn) Close();
    }

    // Notifications

    private void FillNotifications()
    {
        foreach (var type in NotificationType.All)
        {
            var toggle = new ToggleSwitch { Header = type.Title, IsOn = type.IsOn(Model.Settings) };
            toggle.Toggled += (_, _) => type.SetOn(Model.Settings, toggle.IsOn);
            Notifications.Children.Add(toggle);
        }
        var sound = new ToggleSwitch
        {
            Header = "Play a sound for mentions and files sent to you", IsOn = Model.Settings.Get<bool?>("notifications.sound") ?? true,
        };
        sound.Toggled += (_, _) => Model.Settings.Set<bool?>("notifications.sound", sound.IsOn);
        Notifications.Children.Add(sound);
    }

    // Sync

    private void Pause_Toggled(object sender, RoutedEventArgs e)
    {
        if (!filling) Model.IsPaused = Pause.IsOn;
    }

    private void FillIssues()
    {
        var issues = Model.Issues;
        IssuesTitle.Visibility = issues.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        IssueList.Children.Clear();
        foreach (var (path, message) in issues.Take(100)) IssueList.Children.Add(TwoLines(path, message));
    }

    private void Admin_Click(object sender, RoutedEventArgs e) => Model.OpenWeb("server");
}
