using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModsDude.Client.Core;
using ModsDude.Client.Core.Activity;
using ModsDude.Client.Core.Authentication;
using ModsDude.Client.Core.Builds;
using ModsDude.Client.Core.Changes;
using ModsDude.Client.Core.Concurrency;
using ModsDude.Client.Core.Connectivity;
using ModsDude.Client.Core.Extensions;
using ModsDude.Client.Core.GameProcesses;
using ModsDude.Client.Core.Imagery;
using ModsDude.Client.Core.Mods;
using ModsDude.Client.Core.ModsDudeServer;
using ModsDude.Client.Core.Notices;
using ModsDude.Client.Core.Persistence;
using ModsDude.Client.Core.Profiles;
using ModsDude.Client.Core.Repos;
using ModsDude.Client.Core.Savegames;
using ModsDude.Client.Core.Services;
using ModsDude.Client.Core.Sessions;
using ModsDude.Client.Core.Startup;
using ModsDude.Client.Core.Storage;
using ModsDude.Client.Core.Stores;
using ModsDude.Client.Core.Sync;
using ModsDude.Client.Core.Sync.DownloadAhead;
using ModsDude.Client.Core.Updates;
using ModsDude.Client.Core.Users;
using ModsDude.Client.Wpf.Account;
using ModsDude.Client.Wpf.DownloadAhead;
using ModsDude.Client.Wpf.Friends;
using ModsDude.Client.Wpf.Games;
using ModsDude.Client.Wpf.Home;
using ModsDude.Client.Wpf.Mods;
using ModsDude.Client.Wpf.Mods.Imaging;
using ModsDude.Client.Wpf.Mods.Import;
using ModsDude.Client.Wpf.Profiles;
using ModsDude.Client.Wpf.Profiles.Editor;
using ModsDude.Client.Wpf.Repos;
using ModsDude.Client.Wpf.Repos.Archive;
using ModsDude.Client.Wpf.Repos.Members;
using ModsDude.Client.Wpf.Savegames;
using ModsDude.Client.Wpf.Settings;
using ModsDude.Client.Wpf.Shared;
using ModsDude.Client.Wpf.Shared.Behaviors;
using ModsDude.Client.Wpf.Shell;
using ModsDude.Client.Wpf.Shell.AccountBlock;
using ModsDude.Client.Wpf.Shell.BackgroundTasks;
using ModsDude.Client.Wpf.Shell.Diagnostics;
using ModsDude.Client.Wpf.Shell.Modals;
using ModsDude.Client.Wpf.Shell.Navigation;
using ModsDude.Client.Wpf.Shell.Notices;
using ModsDude.Client.Wpf.Shell.Offline;
using ModsDude.Client.Wpf.Shell.SignIn;
using ModsDude.Client.Wpf.Shell.Toasts;
using ModsDude.Client.Wpf.Shell.Tray;
using ModsDude.Client.Wpf.Shell.Updates;
using ModsDude.Client.Wpf.Storage;
using System.IO;
using System.Windows;

namespace ModsDude.Client.Wpf;
public partial class App : Application
{
    private IServiceProvider _serviceProvider = null!;
    private IConfiguration _configuration = null!;
    private FileLoggerProvider _logProvider = null!;

    private SingleInstance? _singleInstance;
    private ITrayService? _tray;
    private IDriftBackstop? _backstop;
    private IChangeWatcher? _changeWatcher;
    private IReconnectWatcher? _reconnectWatcher;
    private IPlaySessionWatcher? _playSessionWatcher;
    private IGameConnectionToasts? _gameConnectionToasts;
    private IContentStoreTidier? _storeTidier;
    private IModMetadataBackfillRunner? _metadataBackfill;
    private IDownloadAheadReporter? _downloadAhead;

    protected override async void OnStartup(StartupEventArgs e)
    {
        // Before anything that has a path, a name or a setting: which install this is decides where
        // its state lives, what its mutex is called and which appsettings it reads.
        var environment = ResolveEnvironment();
        AppIdentity.Initialize(environment);

        // Before anything that can fail, so a failure before the container exists is still written down.
        _logProvider = new FileLoggerProvider();

        StartedApp? started;

        try
        {
            started = Start(e, environment);
        }
        catch (Exception exception)
        {
            FailStartup(exception);

            return;
        }

        if (started is null)
        {
            return;
        }

        var loginPage = _serviceProvider.GetRequiredService<LoginPageViewModel>();

        if (started.InBackground)
        {
            await SignInWithoutInterruptingAsync(loginPage, started.Window);

            return;
        }

        await loginPage.SignInQuietlyAsync();
    }


    /// <summary>
    /// Everything the app needs before it is whole: configuration, the container, the window, the tray
    /// and the watchers.
    /// </summary>
    /// <returns>Null where this process has nothing left to do: another copy is running, or an update was installed.</returns>
    private StartedApp? Start(StartupEventArgs e, string environment)
    {
        // Started by Windows at sign-in rather than by the user: up in the tray, no window, and no
        // browser. See AutostartService.
        var background = e.Args.Contains(AutostartService.BackgroundArgument, StringComparer.OrdinalIgnoreCase);

        // Before configuration or the container: a second copy has nothing to build. It has told the
        // first one to come forward - unless it was a background start, which asks for nothing - and
        // has no reason to exist any longer.
        _singleInstance = SingleInstance.TryAcquire(
            bringExistingForward: background is false,
            restartedFrom: SingleInstance.FindRestartedFrom(e.Args));

        if (_singleInstance is null)
        {
            Shutdown();

            return null;
        }

        var builder = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: false, reloadOnChange: true)
            // Layered on top, and absent until somebody writes one: the deployed server's address
            // lives in appsettings.Production.json, the local one stays in the base file.
            .AddJsonFile($"appsettings.{environment}.json", optional: true, reloadOnChange: true);

        _configuration = builder.Build();

        var serviceCollection = new ServiceCollection();
        ConfigureServices(serviceCollection, _configuration, _logProvider);

        _serviceProvider = serviceCollection.BuildServiceProvider();

        // First instance, and nothing shown yet: the one safe moment to install what was downloaded on an
        // earlier run. See AppUpdater.ApplyPendingAtStartup.
        if (_serviceProvider.GetRequiredService<IAppUpdater>().ApplyPendingAtStartup(e.Args))
        {
            Shutdown();

            return null;
        }

        // Two ways out of the process that the dispatcher handler never sees: a throw on a thread
        // that is not the UI one, and a Task nobody awaited.
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;

        // The one thing the container cannot reach: an attached behaviour XAML constructs itself.
        LazyLoad.UseDiagnostics(
            _serviceProvider.GetRequiredService<ILogger<App>>(),
            _serviceProvider.GetRequiredService<IBackgroundProblemReporter>());

        // Before the first window, so the taskbar button is filed under the same identity as the
        // notifications and the shortcut that makes Windows show them.
        _serviceProvider.GetRequiredService<ISystemToasts>().Register(
            AppIdentity.Name,
            AppIdentity.DisplayName,
            Environment.ProcessPath,
            // An installed copy has the installer's shortcut, made with this same identity.
            ensureShortcut: _serviceProvider.GetRequiredService<IAppUpdater>().IsInstalled is false);

        // Before anything can load the repos, which connects games that connect by themselves.
        _gameConnectionToasts = _serviceProvider.GetRequiredService<IGameConnectionToasts>();
        _gameConnectionToasts.Start();

        var window = _serviceProvider.GetRequiredService<MainWindow>();
        window.DataContext = _serviceProvider.GetRequiredService<MainWindowViewModel>();

        if (background is false)
        {
            window.Show();
        }

        var trayUp = StartBackgroundPresence(window);

        if (background && trayUp is false)
        {
            // Hidden with no icon to bring it back is an app nobody can reach, so it comes up as an
            // ordinary start instead.
            window.Show();
            background = false;
        }

        RepairAutostart();

        // The safety net under the size limit: a store that no longer serves any mod folder is never
        // swept by a sync, and startup is the one moment guaranteed to come round for it.
        _storeTidier = _serviceProvider.GetRequiredService<IContentStoreTidier>();
        _storeTidier.Request();

        // Requested by the shell once the repos are in; held here so the app's end stops it.
        _metadataBackfill = _serviceProvider.GetRequiredService<IModMetadataBackfillRunner>();

        // Whatever a run that crashed or was killed left behind. Nothing is downloading yet.
        _serviceProvider.GetRequiredService<Core.RemoteSources.IRemoteModDownloader>().Sweep();
        _serviceProvider.GetRequiredService<Core.Savegames.ISavegameTransfer>().SweepTemporaryArchives();

        return new StartedApp(window, background);
    }

    /// <summary>
    /// Ends a start that did not make it: says so, and leaves rather than lingering without a window.
    /// </summary>
    /// <remarks>
    /// A plain message box, because the error modal lives in a main window that may not exist or may be
    /// broken. Everything is released before it is up, so the tray cannot offer the broken window and a
    /// second launch is not sent to a copy that is not listening.
    /// </remarks>
    private void FailStartup(Exception exception)
    {
        var log = _logProvider.CreateLogger(typeof(App).FullName!);

        log.LogCritical(exception, "Could not start.");

        try
        {
            foreach (var window in Windows.OfType<Window>())
            {
                window.Hide();

                if (window is MainWindow mainWindow)
                {
                    mainWindow.AllowClose();
                }
            }

            ReleaseResources();
        }
        catch (Exception releaseException)
        {
            log.LogError(releaseException, "Could not release everything after a failed start.");
        }

        MessageBox.Show(
            $"{AppIdentity.DisplayName} could not start.\n\nLog folder:\n{FileLoggerProvider.LogDirectory}",
            AppIdentity.DisplayName,
            MessageBoxButton.OK,
            MessageBoxImage.Error);

        Shutdown(1);
    }


    /// <summary>
    /// Signs in for a start nobody is watching: quietly if the cached account allows it, and otherwise
    /// only once the window has been opened.
    /// </summary>
    /// <remarks>
    /// Logon is exactly when the network is not up yet, so a failure here is logged and the sign-in
    /// waits for the window, where it is retried like any other start.
    /// </remarks>
    private async Task SignInWithoutInterruptingAsync(LoginPageViewModel loginPage, MainWindow window)
    {
        try
        {
            if (await _serviceProvider.GetRequiredService<IAuthenticationService>().TrySignInSilentlyAsync(CancellationToken.None))
            {
                return;
            }
        }
        catch (Exception exception)
        {
            _serviceProvider.GetRequiredService<ILogger<App>>()
                .LogWarning(exception, "Could not sign in quietly at startup; waiting for the window to be opened.");
        }

        await window.WaitUntilShownAsync();

        await loginPage.SignInQuietlyAsync();
    }

    /// <summary>
    /// Keeps a start-at-sign-in entry pointing at where the app actually is, for the install that has one.
    /// </summary>
    /// <remarks>
    /// Logged and forgotten: a registry that cannot be written is a startup entry that stays as it was,
    /// and that is no reason for the app not to come up.
    /// </remarks>
    private void RepairAutostart()
    {
        try
        {
            _serviceProvider.GetRequiredService<IAutostartService>().Reconcile();
        }
        catch (Exception exception)
        {
            _serviceProvider.GetRequiredService<ILogger<App>>()
                .LogWarning(exception, "Could not check the start-with-Windows entry.");
        }
    }


    /// <summary>
    /// Which environment this process is, and from that which install it is. See <see cref="AppIdentity"/>.
    /// </summary>
    /// <remarks>
    /// <b>The build configuration decides, unless told otherwise.</b> A WPF app has no launch profile
    /// setting <c>DOTNET_ENVIRONMENT</c> for it - Visual Studio only sets one where a profile asks -
    /// so leaving it to the variable would make every run Production, including the debug build that
    /// must never touch the real install's files. The variable still wins where it is set, which is
    /// the conventional way to run a build as something else.
    /// </remarks>
    private static string ResolveEnvironment()
    {
        if (Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT") is { Length: > 0 } fromHost)
        {
            return fromHost;
        }

#if DEBUG
        return "Development";
#else
        return AppIdentity.ProductionEnvironment;
#endif
    }


    /// <summary>
    /// Everything that lets the app go on being useful with its window out of sight: the tray icon,
    /// the checks that do not wait to be activated, and the way a second launch reaches this copy.
    /// </summary>
    /// <returns>Whether the tray icon is up, which is what decides whether hiding the window is safe.</returns>
    private bool StartBackgroundPresence(MainWindow window)
    {
        _singleInstance!.ListenForActivation(() => Dispatcher.InvokeAsync(window.ShowFromTray));

        var lifetime = _serviceProvider.GetRequiredService<IAppLifetime>();
        SessionEnding += (_, sessionEnding) => lifetime.OnSessionEnding(sessionEnding);

        _serviceProvider.GetRequiredService<IToastNotifier>().Start();

        _tray = _serviceProvider.GetRequiredService<ITrayService>();
        var trayUp = _tray.Start();

        _backstop = _serviceProvider.GetRequiredService<IDriftBackstop>();
        _backstop.Start();

        _changeWatcher = _serviceProvider.GetRequiredService<IChangeWatcher>();
        _changeWatcher.Start();

        _reconnectWatcher = _serviceProvider.GetRequiredService<IReconnectWatcher>();
        _reconnectWatcher.Start();

        _playSessionWatcher = _serviceProvider.GetRequiredService<IPlaySessionWatcher>();
        _playSessionWatcher.Start();

        _downloadAhead = _serviceProvider.GetRequiredService<IDownloadAheadReporter>();
        _downloadAhead.Start();

        _serviceProvider.GetRequiredService<IAppUpdater>().Start();

        return trayUp;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        ReleaseResources();

        base.OnExit(e);
    }

    /// <summary>
    /// Lets go of everything the start claimed. Each is taken out of its field before it is disposed,
    /// so a second call - a failed start, then the exit it leads to - only releases what is left.
    /// </summary>
    private void ReleaseResources()
    {
        // Nobody is left to answer a click on what is still in Action Center, so it goes with the app.
        _serviceProvider?.GetService<ISystemToasts>()?.ClearAll();

        Interlocked.Exchange(ref _backstop, null)?.Dispose();
        Interlocked.Exchange(ref _changeWatcher, null)?.Dispose();
        Interlocked.Exchange(ref _reconnectWatcher, null)?.Dispose();
        Interlocked.Exchange(ref _playSessionWatcher, null)?.Dispose();
        Interlocked.Exchange(ref _downloadAhead, null)?.Dispose();
        Interlocked.Exchange(ref _gameConnectionToasts, null)?.Dispose();
        Interlocked.Exchange(ref _storeTidier, null)?.Dispose();
        Interlocked.Exchange(ref _metadataBackfill, null)?.Dispose();
        Interlocked.Exchange(ref _tray, null)?.Dispose();
        Interlocked.Exchange(ref _singleInstance, null)?.Dispose();
    }


    private async void Application_DispatcherUnhandledException(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;

        await _serviceProvider.GetRequiredService<IErrorReporter>()
            .ShowAsync(e.Exception, "handling something on the UI thread");
    }

    /// <summary>
    /// A failed <see cref="Task"/> nobody awaited. It reaches here when the task is collected, which
    /// is long after the fact and on a finalizer thread - so there is nothing to show and nothing to
    /// interrupt, only something to write down.
    /// </summary>
    /// <remarks>
    /// Marked observed, deliberately. Leaving it unobserved is a process kill on an app that is very
    /// likely still working, and a fire-and-forget continuation that failed has already cost
    /// whatever it was going to cost by the time this runs.
    /// </remarks>
    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        _serviceProvider.GetRequiredService<ILogger<App>>()
            .LogError(e.Exception, "A task failed and nothing was awaiting it.");

        e.SetObserved();
    }

    /// <summary>
    /// The last thing that runs. Nothing here can stop the process - the runtime is on its way down
    /// - so the only useful act is getting the exception into the file before it goes.
    /// </summary>
    private void OnUnhandledException(object? sender, UnhandledExceptionEventArgs e)
    {
        _serviceProvider.GetRequiredService<ILogger<App>>()
            .LogCritical(e.ExceptionObject as Exception, "Unhandled exception; terminating: {Terminating}.", e.IsTerminating);
    }


    private static void ConfigureServices(IServiceCollection services, IConfiguration configuration, FileLoggerProvider logProvider)
    {
        // A WPF app has no console, so an ILogger with no file behind it is the same as no
        // logger at all. Registered first, so everything composed below can ask for one.
        services.AddLogging(builder =>
        {
            // Configurable so that chasing a quiet failure - imagery that publishes nothing, and
            // says so only at Debug - is an appsettings edit rather than a rebuild.
            builder.SetMinimumLevel(Enum.TryParse<LogLevel>(configuration["Logging:MinimumLevel"], out var level)
                ? level
                : LogLevel.Information);
            // The typed clients log a line per request at Information, which would bury
            // everything worth reading.
            builder.AddFilter("System.Net.Http", LogLevel.Warning);
            builder.AddProvider(logProvider);
        });

        services.AddSingleton<MainWindow>();
        services.AddSingleton<MainWindowViewModel>();

        // Who is left running when the window is closed: the icon that brings it back, and the checks
        // that no longer wait for it to be looked at.
        services.AddSingleton<ITrayService, TrayService>();
        services.AddSingleton<IDriftBackstop, DriftBackstop>();

        // Polls the server's change counters and reads again what moved - see the class.
        services.AddSingleton<IChangeWatcher, ChangeWatcher>();
        services.AddSingleton<IChangePoll, ChangePoll>();
        services.AddSingleton<IUserScopedState>(sp => sp.GetRequiredService<IChangePoll>());
        services.AddSingleton<IUpdateAnnouncementStore, UpdateAnnouncementStore>();

        // Probes the server while it does not answer, and reads everything again once it does - see the class.
        services.AddSingleton<IReconnectWatcher, ReconnectWatcher>();
        services.AddSingleton<IServerReconnect, ServerReconnect>();

        // Looks at which games run, for the check-in reminder and for presence - see the class.
        services.AddSingleton<IPlaySessionWatcher, PlaySessionWatcher>();

        services.AddSingleton<IGameConnectionToasts, GameConnectionToasts>();

        // Keeps trying sign-in and the first repo load until something answers.
        services.AddSingleton<IConnectionRetry, ConnectionRetry>();

        // Windows notifications: the toolkit behind one seam, and the object that decides when the
        // window's own notices and toasts are worth sending through it.
        services.AddSingleton<ISystemToasts, WindowsToasts>();
        services.AddSingleton<IToastNotifier, ToastNotifier>();

        // Updates for an installed copy. One object seen two ways: the column and the tray ask it whether
        // something is waiting, the Settings page and the shell ask it for the rest.
        services.AddSingleton(sp => new Lazy<MainWindow>(sp.GetRequiredService<MainWindow>));
        services.AddSingleton<IAppLifetime, AppLifetime>();
        services.AddSingleton<ISessionEnd, SessionEnd>();
        services.AddSingleton<IAppUpdater>(sp => new AppUpdater(
            configuration["Updates:GithubRepository"],
            configuration["Updates:Directory"],
            sp.GetRequiredService<IServerCompatibility>(),
            sp.GetRequiredService<IAppLifetime>(),
            sp.GetRequiredService<ILogger<AppUpdater>>()));
        services.AddSingleton<IUpdateStatus>(sp => sp.GetRequiredService<IAppUpdater>());

        // Only the production install ever registers itself; see AutostartService for why, and for
        // why a debug build running under the dotnet host has nothing stable to register anyway.
        services.AddSingleton<IStartupRegistry, RegistryStartupRegistry>();
        services.AddSingleton<IAutostartService>(sp => new AutostartService(
            sp.GetRequiredService<IStartupRegistry>(),
            AppIdentity.Name,
            Environment.ProcessPath,
            AppIdentity.IsProduction));

        services.AddFactory<MainPageViewModel>();
        services.AddFactory<SettingsPageViewModel>();
        services.AddFactory<GeneralSettingsPageViewModel>();
        services.AddFactory<StoragePageViewModel>();
        services.AddFactory<AccountPageViewModel>();
        services.AddSingleton<RepoAdminPageViewModel.Factory>();
        services.AddSingleton<RepoOverviewPageViewModel.Factory>();
        services.AddSingleton<RepoMembersPageViewModel.Factory>();
        services.AddFactory<HomePageViewModel>();
        services.AddSingleton<HomeRepoListViewModel.Factory>();
        services.AddFactory<JoinOrCreatePageViewModel>();
        services.AddTransient<JoinRepoFormViewModel>();
        services.AddTransient<CreateRepoFormViewModel>();
        services.AddTransient<TrustCodeFormViewModel>();
        services.AddSingleton<RepoPageViewModel.Factory>();
        services.AddSingleton<ProfilePageViewModel.Factory>();
        services.AddSingleton<ProfileOverviewPageViewModel.Factory>();
        services.AddSingleton<ManageProfileViewModel.Factory>();
        services.AddSingleton<ProfileModsEditorPageViewModel.Factory>();
        services.AddSingleton<ProfileModsPageViewModel.Factory>();
        services.AddSingleton<ProfileHistoryPageViewModel.Factory>();
        services.AddSingleton<ConnectGamePageViewModel.Factory>();
        services.AddSingleton<GamePageViewModel.Factory>();
        services.AddSingleton<GameStatusViewModel.Factory>();
        services.AddSingleton<RepoModsPageViewModel.Factory>();
        services.AddSingleton<RepoSavegamesPageViewModel.Factory>();
        services.AddSingleton<RepoArchivePageViewModel.Factory>();
        services.AddFactory<ArchivePageViewModel>();
        services.AddSingleton<FriendActivityListViewModel.Factory>();

        services.AddSingleton<INavigationLockService, NavigationLockService>();
        services.AddTransient<NavigationManager>();
        services.AddSingleton<IRetainedPages, RetainedPages>();
        services.AddSingleton<IUserScopedState>(sp => sp.GetRequiredService<IRetainedPages>());

        // One table of who is touching what, for the whole process. A singleton is not a convenience
        // here - it is the entire mechanism, since two of these would be two sets of claims that
        // cannot see each other and therefore no claims at all.
        services.AddSingleton<IResourceLeases, ResourceLeases>();
        services.AddSingleton<ISessionWork, SessionWork>();

        // One notice for the whole app, and one way in to it from outside the sidebar.
        services.AddSingleton<IShellNavigationService, ShellNavigationService>();
        services.AddSingleton<IProfileApplyService, ProfileApplyService>();

        // What friends are on: the report every activation makes, the one read every surface draws from,
        // and the one gesture that follows them. See FriendActivityService.
        services.AddSingleton<IGameActivityReporter, GameActivityReporter>();
        services.AddSingleton<IFriendActivitySeen, StateStoreFriendActivitySeen>();
        services.AddSingleton<IFriendActivityService, FriendActivityService>();
        services.AddSingleton<IUserScopedState>(sp => sp.GetRequiredService<IFriendActivityService>());
        services.AddSingleton<IFriendActivityEnvironment, FriendActivityEnvironment>();
        services.AddSingleton<IFriendFollowService, FriendFollowService>();
        services.AddSingleton<IPresenceReporter, PresenceReporter>();
        services.AddSingleton<IUserScopedState>(sp => sp.GetRequiredService<IPresenceReporter>());

        // Where the profile a game follows stands against its folders, asked once for the sidebar rows,
        // the repo entries and the header rather than three times with three chances to disagree.
        services.AddSingleton<IProfileSyncStatusService, ProfileSyncStatusService>();

        // The other half of that pair: one way into an import, so the repo claim and the two
        // questions an import cannot answer for itself live somewhere a new page cannot forget them.
        services.AddSingleton<IModImportCoordinator, ModImportCoordinator>();

        // And the third of the set: a profile save claims the profile, runs the import under it, and
        // outlives the editor that started it - which is what stopped a navigation mid-upload from
        // registering the files and never writing the revision.
        services.AddSingleton<IProfileSaveService, ProfileSaveService>();

        // The savegame verbs, shared by the Saves list and a profile's Overview.
        services.AddSingleton<ISavegameOffers, SavegameOffers>();
        services.AddSingleton<IHeldSavegameNames, HeldSavegameNames>();
        services.AddSingleton<ISavegameOperations, SavegameOperations>();
        services.AddSingleton<ISavegameCheckInFlow, SavegameCheckInFlow>();
        services.AddSingleton<IRepoDeparture, RepoDeparture>();
        services.AddSingleton<ISavegameDisconnectFlow, SavegameDisconnectFlow>();
        services.AddSingleton<IGameDisconnectFlow, GameDisconnectFlow>();
        services.AddSingleton<ISavegameProfileActivation, SavegameProfileActivation>();
        services.AddSingleton<ISavegameCheckOutContextBuilder, SavegameCheckOutContextBuilder>();
        services.AddSingleton<ISavegameCheckOutFlow, SavegameCheckOutFlow>();
        services.AddSingleton<ISavegamePublishFlow, SavegamePublishFlow>();

        // The column on the right and the two things it is built from: what the notices are allowed
        // to ask the running app, and what the user has waved away.
        services.AddSingleton<NoticeCenterViewModel>();
        services.AddSingleton<INoticeEnvironment, NoticeEnvironment>();
        services.AddSingleton<IDismissalLedger, DismissalLedger>();
        services.AddSingleton<IUserScopedState>(sp => sp.GetRequiredService<IDismissalLedger>());

        // Both faces of one object again: everything that absorbs a failure reports it through the
        // interface, and the column draws a notice per kind out of what those reports add up to.
        services.AddSingleton<IBackgroundProblemSource, BackgroundProblemSource>();
        services.AddSingleton<IBackgroundProblemReporter>(sp => sp.GetRequiredService<IBackgroundProblemSource>());

        // And once more for work in progress: everything long-running announces itself through the
        // interface, and the shell draws the strip along the top out of whatever is still running.
        services.AddSingleton<BackgroundTaskViewModel>();
        services.AddSingleton<IBackgroundTaskReporter>(sp => sp.GetRequiredService<BackgroundTaskViewModel>());

        // Both faces once more: everything that has just done something says so through the interface,
        // and the shell draws the card along the bottom edge out of what is still up.
        services.AddSingleton<ToastCenterViewModel>();
        services.AddSingleton<IToastService>(sp => sp.GetRequiredService<ToastCenterViewModel>());

        services.AddSingleton<BuildMismatchViewModel>();
        services.AddSingleton<AccountBlockedViewModel>();
        services.AddSingleton<OfflineViewModel>();

        services.AddSingleton<ModListItemViewModel.Factory>();

        // Singleton because switching user is what replaces the shell it is drawn in.
        services.AddSingleton<AccountViewModel>();
        services.AddSingleton<IAccountSwitcher, AccountSwitcher>();
        services.AddSingleton<LoginPageViewModel>();
        services.AddSingleton<SignInRequiredViewModel>();

        services.AddSingleton<IModalService>(sp => sp.GetRequiredService<MainWindowViewModel>());
        // The shell is the modal host, so anything the shell itself is built from has to ask for the
        // host after the fact rather than as a constructor argument. See ProfileApplyService.
        services.AddSingleton(sp => new Lazy<IModalService>(sp.GetRequiredService<IModalService>));
        services.AddSingleton<IFilePickerService, FilePickerService>();

        // Everything the user is told went wrong goes through here, which is what makes the log a
        // by-product of the modal rather than a second thing every catch block has to remember.
        services.AddSingleton<IErrorReporter, ErrorReporter>();

        // Singleton so the decoded thumbnails survive navigating away from a page and back.
        services.AddSingleton<IModImageProvider, ModImageProvider>();

        // One cache per machine, not one per volume: images are always copies, so the hardlink
        // constraint that makes content stores per-volume does not apply to them.
        services.AddSingleton<IModImageCache>(sp => new ModImageCache(
            () => sp.GetRequiredService<IClientSettingsRepository>().Read(x => x.ImageCache),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<ModImageCache>>()));
        services.AddSingleton<IModImageStore, ModImageStore>();
        services.AddSingleton<IModImagerySource, ModImagerySource>();

        // Profile pictures are addresses in the same store, drawn through the same provider.
        services.AddSingleton<IUserAvatarFactory, UserAvatarFactory>();

        // Both faces of one object: the import track fires it and forgets, and a row about to draw
        // a registered version with no imagery waits for what came back.
        services.AddSingleton<ModImagePublisher>();
        services.AddSingleton<IModImagePublisher>(sp => sp.GetRequiredService<ModImagePublisher>());
        services.AddSingleton<IModImageBackfill>(sp => sp.GetRequiredService<ModImagePublisher>());

        // Every store changes on the UI thread, which is the thread everything bound to it reads from.
        services.AddSingleton<IStoreDispatcher>(_ => new WpfStoreDispatcher(Current.Dispatcher));

        services.AddSingleton<IRepoStore, RepoStore>();
        services.AddSingleton<IProfileStore, ProfileStore>();
        services.AddSingleton<IModStore, ModStore>();
        services.AddSingleton<IStoreUsageService, StoreUsageService>();
        services.AddSingleton<IModMetadataBackfill, ModMetadataBackfill>();
        services.AddSingleton<IModMetadataBackfillRunner, ModMetadataBackfillRunner>();
        services.AddSingleton<IDownloadAheadFacts, DownloadAheadFacts>();
        services.AddSingleton<IDownloadAheadService, DownloadAheadService>();
        services.AddSingleton<IUserScopedState>(sp => sp.GetRequiredService<IDownloadAheadService>());
        services.AddSingleton<IDownloadAheadReporter, DownloadAheadReporter>();
        services.AddSingleton<INetworkCostMonitor, WindowsNetworkCostMonitor>();
        services.AddSingleton<IProfileService, ProfileService>();
        services.AddSingleton<IMembershipService, MembershipService>();
        services.AddSingleton<IInviteService, InviteService>();
        services.AddSingleton<ITrustCodeService, TrustCodeService>();
        services.AddSingleton<ICurrentUserStore, CurrentUserStore>();
        services.AddSingleton<IUserAccountService, UserAccountService>();
        services.AddSingleton<IGameRepository, GameRepository>();

        // Sync's store eviction has to spare what other games are running, and the game list
        // is the only thing that knows which folders those are.
        services.AddSingleton<IModFolders>(sp => sp.GetRequiredService<IGameRepository>());

        // The drift monitor asks the same list for the folder and the standing intent behind each one.
        services.AddSingleton<IDriftCandidateSource>(sp => sp.GetRequiredService<IGameRepository>());
        services.AddSingleton<IClientSettingsRepository, ClientSettingsRepository>();
        // A catalog is created per surface and disposed with it, so its per-source scan cache lives
        // exactly as long as the page whose checkboxes recompose from it.
        services.AddSingleton<ModCatalog.Factory>();

        // What the shell drops when the signed-in user changes. Everything else the client holds
        // describes this machine's game installations and survives the switch - see IUserScopedState.
        services.AddSingleton<IUserScopedState>(sp => sp.GetRequiredService<IRepoStore>());
        services.AddSingleton<IUserScopedState>(sp => sp.GetRequiredService<IProfileStore>());
        services.AddSingleton<IUserScopedState>(sp => sp.GetRequiredService<IModStore>());
        services.AddSingleton<IUserScopedState>(sp => sp.GetRequiredService<ICurrentUserStore>());

        // The same object again, for the one fact the drift check needs of it: which revision each
        // profile it has read is on. It answers null for every repo not read yet.
        services.AddSingleton<IProfileRevisions>(sp => sp.GetRequiredService<IProfileStore>());
        services.AddSingleton<IProfileRevisionComparer>(sp => sp.GetRequiredService<IProfileService>());
        services.AddSingleton<IKnownRepos>(sp => sp.GetRequiredService<IRepoStore>());

        // The savegame counterpart: the drift check reads the head and claim of every savegame held here
        // from the same store the pages read.
        services.AddSingleton<ISavegameStore, SavegameStore>();
        services.AddSingleton<ISavegameSightings>(sp => sp.GetRequiredService<ISavegameStore>());
        services.AddSingleton<IUserScopedState>(sp => sp.GetRequiredService<ISavegameStore>());
        services.AddSingleton<IHeldSavegameClaims, HeldSavegameClaims>();
        services.AddSingleton<IRepoWork, RepoWork>();

        // Which processes are which game comes off the repos' adapters, for the same reason the
        // savegame adapters do: a game does not carry the base settings that hydrate one.
        services.AddSingleton<IGameProcessNames, RepoGameProcessNames>();
        services.AddSingleton<IModTargetAdapters, RepoModTargetAdapters>();
        services.AddSingleton<IGameProcesses, SystemGameProcesses>();
        services.AddSingleton<IGameRunningMonitor, GameRunningMonitor>();
        services.AddSingleton<IPlaySessionWatch, PlaySessionWatch>();

        services.AddCore<IAuthenticationService>(configuration["ModsDudeServer:BaseUrl"]
            ?? throw new InvalidOperationException("'ModsDudeServer:BaseUrl' is missing from appsettings.json."));
        services.AddSingleton<ITokenStore, ProtectedTokenStore>();
        services.AddSingleton<IBrowserLauncher, ShellBrowserLauncher>();
        services.AddSingleton<IAuthenticationService, AuthenticationService>();
        services.AddSingleton<ClientConfiguration>();
        services.AddSingleton<IStateStore, StateStore>();
    }


    private sealed record StartedApp(MainWindow Window, bool InBackground);
}
