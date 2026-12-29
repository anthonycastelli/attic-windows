using Attic.Core;
using CommunityToolkit.Mvvm.Input;
using H.NotifyIcon;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Windows.AppLifecycle;
using Microsoft.Windows.AppNotifications;
using Windows.ApplicationModel.Activation;
using Windows.UI.ViewManagement;

namespace Attic.App;

public partial class App : Application
{
    private readonly UISettings appearance = new();
    private TaskbarIcon? icon;
    private TrayWindow? tray;
    private WelcomeWindow? welcome;
    private SettingsWindow? settings;

    public App()
    {
        InitializeComponent();
        // Attic lives by the clock: closing a window isn't quitting.
        DispatcherShutdownMode = DispatcherShutdownMode.OnExplicitShutdown;
        UnhandledException += (_, failure) => Log.Error("Unhandled", failure.Exception);
    }

    public static new App Current => (App)Application.Current;
    public static AppModel Model { get; private set; } = null!;
    public static DispatcherQueue Dispatcher { get; private set; } = null!;

    protected override async void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        Dispatcher = DispatcherQueue.GetForCurrentThread();
        // Before anything else, so a click on a notification that started Attic isn't lost.
        AppNotificationManager.Default.NotificationInvoked += (_, clicked) => Dispatcher.TryEnqueue(() => Notices.Open(clicked.Arguments));
        AppNotificationManager.Default.Register();

        Model = new AppModel();
        tray = new TrayWindow();
        ShowIcon();
        AppInstance.GetCurrent().Activated += (_, activation) => Dispatcher.TryEnqueue(() => Activate(activation));

        await Model.StartAsync();
        var launch = AppInstance.GetCurrent().GetActivatedEventArgs();
        if (launch.Kind == ExtendedActivationKind.Protocol) Activate(launch);
        else if (!Model.IsSignedIn && launch.Kind != ExtendedActivationKind.StartupTask) ShowWelcome();
    }

    /// <summary>A link, or Attic opened from Start while it's running.</summary>
    private void Activate(AppActivationArguments activation)
    {
        if (activation.Data is IProtocolActivatedEventArgs link)
        {
            // Back from the browser, or an invite.
            if (Model.IsSignedIn) return;
            ShowWelcome();
            welcome!.Open(link.Uri);
        }
        else if (Model.IsSignedIn) tray!.Toggle();
        else ShowWelcome();
    }

    private void ShowIcon()
    {
        icon = new TaskbarIcon
        {
            ToolTipText = "Attic",
            NoLeftClickDelay = true,
            LeftClickCommand = new RelayCommand(() => tray!.Toggle()),
            RightClickCommand = new RelayCommand(() => tray!.Toggle()),
        };
        UpdateIcon();
        icon.ForceCreate();
        appearance.ColorValuesChanged += (_, _) => Dispatcher.TryEnqueue(UpdateIcon);
        Model.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(AppModel.StatusLine)) icon.ToolTipText = $"Attic\n{Model.StatusLine}";
        };
    }

    /// <summary>The taskbar can be dark while apps are light, so this reads its own setting.</summary>
    private void UpdateIcon()
    {
        var isLight = Microsoft.Win32.Registry.GetValue(
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme", 0) is 1;
        icon!.IconSource = new BitmapImage(new Uri($"ms-appx:///Assets/Tray-{(isLight ? "black" : "white")}.ico"));
    }

    public void ShowWelcome()
    {
        if (welcome is null)
        {
            welcome = new WelcomeWindow();
            welcome.Closed += (_, _) => welcome = null;
        }
        welcome.Activate();
    }

    public void ShowSettings()
    {
        if (settings is null)
        {
            settings = new SettingsWindow();
            settings.Closed += (_, _) => settings = null;
        }
        settings.Activate();
    }

    public async Task QuitAsync()
    {
        icon?.Dispose();
        await Model.StopAsync();
        AppNotificationManager.Default.Unregister();
        Exit();
    }
}
