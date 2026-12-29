using System.Collections.ObjectModel;
using Attic.Core.Activity;
using Attic.Core.Client;
using Attic.Core.Sync;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Attic.App;

/// <summary>A file moving now, or something that happened lately.</summary>
public sealed record ActivityRow(string Glyph, string Name, string Detail, double Fraction, Visibility IsMoving)
{
    public static ActivityRow From(Transfer transfer) => new(
        transfer.Direction == TransferDirection.Upload ? "\uE898" : "\uE896", transfer.Name,
        $"{Format.Size(transfer.Completed)} of {Format.Size(transfer.Total)}"
            + (transfer.TimeRemaining is { } left ? $" · {TimeLeft.Text(left)}" : ""),
        transfer.Fraction, Visibility.Visible);

    public static ActivityRow From(ActivityEntry entry) => new(entry.Kind switch
    {
        ActivityKind.Uploaded => "\uE898",
        ActivityKind.Downloaded => "\uE896",
        ActivityKind.Conflict => "\uE7BA",
        ActivityKind.LinkCopied => "\uE71B",
        ActivityKind.Created => "\uE8F4",
        ActivityKind.Renamed => "\uE8AC",
        ActivityKind.Moved => "\uE8DE",
        _ => "\uE74D",
    }, entry.Name, $"{entry.Label} · {Format.Ago(entry.At)}", 0, Visibility.Collapsed);
}

/// <summary>The window over the taskbar icon: the server and connection, what's moving, what
/// happened lately, and the things people do most.</summary>
public sealed partial class TrayWindow : Window
{
    private const int Width = 360;
    private const int Height = 520;

    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private DateTime hiddenAt;

    public TrayWindow()
    {
        InitializeComponent();
        var presenter = (OverlappedPresenter)AppWindow.Presenter;
        presenter.SetBorderAndTitleBar(true, false);
        (presenter.IsResizable, presenter.IsMaximizable, presenter.IsMinimizable, presenter.IsAlwaysOnTop) = (false, false, false, true);
        AppWindow.IsShownInSwitchers = false;
        timer.Tick += (_, _) => Refresh();
        Activated += (_, change) =>
        {
            if (change.WindowActivationState == WindowActivationState.Deactivated) Hide();
        };
        // Closed with Alt+F4: it's needed again, so only hide.
        AppWindow.Closing += (_, closing) =>
        {
            closing.Cancel = true;
            Hide();
        };
    }

    public ObservableCollection<ActivityRow> Rows { get; } = [];

    private static AppModel Model => App.Model;

    public void Toggle()
    {
        // The click that hides it by taking focus is the same one that asks for it.
        if (AppWindow.IsVisible || DateTime.UtcNow - hiddenAt < TimeSpan.FromMilliseconds(300))
        {
            Hide();
            return;
        }
        Refresh();
        var scale = this.Scale();
        var (width, height, gap) = ((int)(Width * scale), (int)(Height * scale), (int)(12 * scale));
        var area = DisplayArea.Primary.WorkArea;
        AppWindow.MoveAndResize(new(area.X + area.Width - width - gap, area.Y + area.Height - height - gap, width, height));
        Activate();
        timer.Start();
        _ = Model.RefreshAccountAsync();
    }

    private void Hide()
    {
        if (!AppWindow.IsVisible) return;
        timer.Stop();
        hiddenAt = DateTime.UtcNow;
        AppWindow.Hide();
    }

    private void Refresh()
    {
        var account = Model.Account;
        var signedIn = account is not null;
        ServerName.Text = account?.ServerName ?? "Attic isn't set up yet.";
        Status.Text = signedIn ? Model.StatusLine : Model.SignedOutReason ?? "Sign in to put your files in File Explorer.";
        RouteIcon.Glyph = Model.Route.Kind switch { RouteKind.Home => "\uE80F", RouteKind.Away => "\uE774", _ => "\uF384" };

        Storage.Visibility = Show(signedIn);
        StorageBar.Value = account?.User.StorageFraction ?? 0;
        StorageBar.ShowPaused = account?.User.StorageFraction is >= 0.8 and < 0.95;
        StorageBar.ShowError = account?.User.StorageFraction is >= 0.95;
        StorageText.Text = account?.User is { } user
            ? user.StorageTotalBytes is { } total ? $"{Format.Size(user.UsedBytes)} of {Format.Size(total)} used" : $"{Format.Size(user.UsedBytes)} used"
            : "";

        var mustSignIn = !signedIn || Model.State == SyncState.NeedsSignIn;
        SignInButton.Visibility = Show(mustSignIn);
        SignInButton.Content = signedIn ? "Sign In Again…" : Model.SignedOutReason is null ? "Set Up Attic…" : "Sign In…";
        AppUpdate.IsOpen = Model.AppUpdate is not null;
        AppUpdate.Message = $"Attic {Model.AppUpdate?.Version} is available.";
        var issues = Model.Issues;
        Problems.IsOpen = issues.Count > 0;
        Problems.Message = issues.Count == 0 ? "" : issues.Count == 1
            ? $"“{issues[0].Key}” can't sync: {issues[0].Value}" : $"{issues.Count} items can't sync. See Settings › Sync.";

        foreach (var button in new[] { FolderButton, WebButton, PauseButton, SettingsButton, SignOutButton }) button.IsEnabled = signedIn;
        PauseButton.Icon = new SymbolIcon(Model.IsPaused ? Symbol.Play : Symbol.Pause);
        PauseButton.Label = Model.IsPaused ? "Resume Sync" : "Pause Sync";
        ToolTipService.SetToolTip(PauseButton, Model.IsPaused ? "Resume syncing" : "Pause syncing until you resume");

        var rows = signedIn
            ? Model.Transfers.Active.Take(3).Select(ActivityRow.From).Concat(Model.Activity.Entries.Take(8).Select(ActivityRow.From)).ToList() : [];
        ActivityTitle.Visibility = Show(rows.Count > 0);
        // Only what changed, so the list doesn't flicker every second.
        for (var i = 0; i < rows.Count; i++)
        {
            if (i == Rows.Count) Rows.Add(rows[i]);
            else if (Rows[i] != rows[i]) Rows[i] = rows[i];
        }
        while (Rows.Count > rows.Count) Rows.RemoveAt(Rows.Count - 1);
    }

    private static Visibility Show(bool on) => on ? Visibility.Visible : Visibility.Collapsed;

    private async void SignIn_Click(object sender, RoutedEventArgs e)
    {
        Hide();
        if (Model.IsSignedIn) await Model.SignInAgainAsync();
        else App.Current.ShowWelcome();
    }

    private void Update_Click(object sender, RoutedEventArgs e)
    {
        if (Model.AppUpdate is { } release) AppModel.Open(release.Page.AbsoluteUri);
    }

    private void Folder_Click(object sender, RoutedEventArgs e) => Model.OpenFolder();
    private void Web_Click(object sender, RoutedEventArgs e) => Model.OpenWeb("");

    private void Pause_Click(object sender, RoutedEventArgs e)
    {
        Model.IsPaused = !Model.IsPaused;
        Refresh();
    }

    private void Settings_Click(object sender, RoutedEventArgs e) => App.Current.ShowSettings();

    private async void SignOut_Click(object sender, RoutedEventArgs e) => await ConfirmSignOutAsync();

    public static async Task ConfirmSignOutAsync()
    {
        if (await Question.AskAsync("Sign out of Attic on this PC?",
            "Attic leaves File Explorer. Your files stay on your server. Any that hadn't uploaded yet are kept in a folder on this PC."))
        {
            await Model.SignOutAsync();
        }
    }

    private async void Quit_Click(object sender, RoutedEventArgs e) => await App.Current.QuitAsync();
}
