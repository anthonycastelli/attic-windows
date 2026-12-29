using System.Collections.ObjectModel;
using Attic.Core.Api;
using Attic.Core.Client;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Attic.App;

public sealed record ServerRow(ServerProbe Probe)
{
    public string Name => Probe.Info.Name;
    public string Detail => $"{Probe.Url.Host} · Attic {Probe.Info.Version}";
}

/// <summary>First run: pick the server, sign in, and Attic is in File Explorer.</summary>
public sealed partial class WelcomeWindow : Window
{
    private enum Step { Connect, SignIn, Done }

    private readonly ServerDiscovery discovery = new();
    private Step step = Step.Connect;
    private ServerProbe? probe;
    private string? inviteCode;
    private BrowserSignIn? browser;
    /// <summary>A browser sign-in waiting for the two-factor code.</summary>
    private string? browserCode;

    public WelcomeWindow()
    {
        InitializeComponent();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(Bar);
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "Attic.ico"));
        this.Center(560, 720);
        Reason.IsOpen = App.Model.SignedOutReason is not null;
        Reason.Message = App.Model.SignedOutReason ?? "";
        discovery.Found += found => App.Dispatcher.TryEnqueue(() => Add(found));
        discovery.Start();
        Closed += (_, _) => discovery.Dispose();
        Show(Step.Connect);
        _ = StopSearchingSoonAsync();
    }

    public ObservableCollection<ServerRow> Servers { get; } = [];

    private void Add(ServerProbe found)
    {
        Searching.Visibility = Visibility.Collapsed;
        if (Servers.Any(row => row.Probe.Info.ServerID == found.Info.ServerID)) return;
        var index = Servers.TakeWhile(row => string.Compare(row.Name, found.Info.Name, StringComparison.CurrentCultureIgnoreCase) < 0).Count();
        Servers.Insert(index, new ServerRow(found));
    }

    private async Task StopSearchingSoonAsync()
    {
        await Task.Delay(TimeSpan.FromSeconds(6));
        Searching.Visibility = Visibility.Collapsed;
    }

    /// <summary>attic://join from an invite, or attic://auth back from the browser.</summary>
    public async void Open(Uri link)
    {
        if (InviteLink.Parse(link.OriginalString) is not null)
        {
            Address.Text = link.OriginalString;
            Show(Step.Connect);
            await ConnectAsync();
            return;
        }
        if (BrowserSignIn.ReadCallback(link) is not { } result || browser is null) return;
        if (result.Code is { } code)
        {
            browserCode = code;
            await SignInAsync();
        }
        else if (result.Error is { } error) Fail(error);
    }

    private void Show(Step next)
    {
        step = next;
        ConnectStep.Visibility = next == Step.Connect ? Visibility.Visible : Visibility.Collapsed;
        SignInStep.Visibility = next == Step.SignIn ? Visibility.Visible : Visibility.Collapsed;
        DoneStep.Visibility = next == Step.Done ? Visibility.Visible : Visibility.Collapsed;
        BackButton.Visibility = next == Step.SignIn ? Visibility.Visible : Visibility.Collapsed;
        NextButton.Content = next switch { Step.Connect => "Continue", Step.SignIn => "Sign In", _ => "Open Attic" };
        Fail(null);
        if (next == Step.SignIn) ShowSignIn(probe!);
    }

    private void ShowSignIn(ServerProbe server)
    {
        var joining = inviteCode is not null;
        SignInTitle.Text = joining ? $"Join {server.Info.Name}" : $"Sign in to {server.Info.Name}";
        Username.Visibility = joining ? Visibility.Collapsed : Visibility.Visible;
        Password.Header = joining ? "Choose a password" : "Password";
        AskForCode(false);

        // These run on the server's own pages, at an address a browser can open.
        Visibility Offers(bool offered) => offered && !joining && server.BrowserBase is not null ? Visibility.Visible : Visibility.Collapsed;
        PasskeyButton.Visibility = Offers(server.Info.Passkeys == true);
        GoogleButton.Visibility = Offers(server.Info.SignInProviders?.Contains("google") == true);
        AppleButton.Visibility = Offers(server.Info.SignInProviders?.Contains("apple") == true);

        CertificateNote.Text = server.Url.Scheme == "http" ? $"{server.Url.Host} · not encrypted"
            : server.IsPubliclyTrusted ? $"Certificate verified for {server.Url.Host}"
            : server.Pin is { } pin ? $"Certificate {CertificateTrust.DisplayFingerprint(pin)} for {server.Url.Host} · this PC will remember it" : "";
    }

    private void AskForCode(bool ask)
    {
        Code.Visibility = ask ? Visibility.Visible : Visibility.Collapsed;
        Code.Text = "";
        if (ask) Code.Focus(FocusState.Programmatic);
    }

    private void Fail(string? message)
    {
        Problem.IsOpen = message is not null;
        Problem.Message = message ?? "";
    }

    private void SetWorking(bool working)
    {
        Working.IsActive = working;
        NextButton.IsEnabled = BackButton.IsEnabled = OtherWays.IsHitTestVisible = !working;
    }

    private void Server_Chosen(object sender, SelectionChangedEventArgs e)
    {
        if (ServerList.SelectedItem is not null) Address.Text = "";
    }

    private void Address_Changed(object sender, TextChangedEventArgs e)
    {
        if (Address.Text.Length > 0) ServerList.SelectedItem = null;
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        (browser, browserCode) = (null, null);
        Show(Step.Connect);
    }

    private async void Next_Click(object sender, RoutedEventArgs e)
    {
        switch (step)
        {
            case Step.Connect:
                await ConnectAsync();
                break;
            case Step.SignIn:
                await SignInAsync();
                break;
            default:
                App.Model.OpenFolder();
                Close();
                break;
        }
    }

    private async Task ConnectAsync()
    {
        if (ServerList.SelectedItem is ServerRow chosen)
        {
            (probe, inviteCode) = (chosen.Probe, null);
            Show(Step.SignIn);
            return;
        }
        if (InviteLink.ServerAddress(Address.Text) is not { } address)
        {
            Fail("Enter an address like attic.example.com.");
            return;
        }
        SetWorking(true);
        try
        {
            probe = await SignIn.ProbeAsync(address);
            inviteCode = InviteLink.Parse(Address.Text)?.Code;
            Show(Step.SignIn);
        }
        catch (Exception error) when (error is HttpRequestException or AtticException)
        {
            Fail($"No Attic server answered at {address.Host}.");
        }
        finally
        {
            SetWorking(false);
        }
    }

    private async Task SignInAsync()
    {
        if (probe is not { } server) return;
        var code = Code.Visibility == Visibility.Visible ? Code.Text.Trim() : null;
        SetWorking(true);
        try
        {
            var store = App.Model.Store;
            var client = browserCode is { } given && browser is { } session
                ? await SignIn.WithBrowserCodeAsync(server, given, session.Verifier, code, store)
                : inviteCode is { } invite
                    ? await SignIn.WithInviteAsync(server, invite, Password.Password, store)
                    : await SignIn.WithPasswordAsync(server, Username.Text.Trim(), Password.Password, code, store);
            Password.Password = "";
            await App.Model.SignedInAsync(client);
            Show(Step.Done);
        }
        catch (AtticException error) when (error.Code == ApiErrorCode.TwoFactorRequired)
        {
            Fail(code is null ? null : error.Message);
            AskForCode(true);
        }
        catch (AtticException error)
        {
            (browser, browserCode) = (null, null);
            AskForCode(false);
            Fail(error.Message);
        }
        finally
        {
            SetWorking(false);
        }
    }

    private void Passkey_Click(object sender, RoutedEventArgs e) => StartBrowser((session, address) => session.PasskeyURL(address));
    private void Google_Click(object sender, RoutedEventArgs e) => StartBrowser((session, address) => session.ProviderURL(address, "google"));
    private void Apple_Click(object sender, RoutedEventArgs e) => StartBrowser((session, address) => session.ProviderURL(address, "apple"));

    private void StartBrowser(Func<BrowserSignIn, Uri, Uri> page)
    {
        if (probe?.BrowserBase is not { } address) return;
        (browser, browserCode) = (new BrowserSignIn(), null);
        AskForCode(false);
        AppModel.Open(page(browser, address).AbsoluteUri);
    }
}
