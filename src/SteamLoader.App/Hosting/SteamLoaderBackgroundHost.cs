using SteamLoader.App.Infrastructure.Assets;
using SteamLoader.App.Infrastructure.Artwork;
using SteamLoader.App.Infrastructure.AutoSisir;
using SteamLoader.App.Infrastructure.AppStart;
using SteamLoader.App.Infrastructure.Audio;
using SteamLoader.App.Infrastructure.Display;
using SteamLoader.App.Infrastructure.Discord;
using SteamLoader.App.Infrastructure.Curtain;
using SteamLoader.App.Infrastructure.Helpers;
using SteamLoader.App.Infrastructure.Hltb;
using SteamLoader.App.Infrastructure.Handheld;
using SteamLoader.App.Infrastructure.Performance;
using SteamLoader.App.Infrastructure.PluginStore;
using SteamLoader.App.Infrastructure.Processes;
using SteamLoader.App.Infrastructure.Settings;
using SteamLoader.App.Infrastructure.SmartHome;
using SteamLoader.App.Infrastructure.Store;
using SteamLoader.App.Infrastructure.StoreSync;
using SteamLoader.App.Infrastructure.Steam;
using SteamLoader.App.Infrastructure.SystemTools;
using SteamLoader.App.Infrastructure.Themes;
using SteamLoader.App.Services;

namespace SteamLoader.App.Hosting;

public sealed class SteamLoaderBackgroundHost
{
    private static readonly Uri DebugEndpoint = new("http://127.0.0.1:8080");
    private static readonly Uri ApiBaseUri = new("http://127.0.0.1:47652/");
    private static readonly Uri CssLoaderApiUri = new("http://127.0.0.1:35821/req");
    private readonly SteamLoaderHostState _hostState;

    public SteamLoaderBackgroundHost(SteamLoaderHostState hostState)
    {
        _hostState = hostState;
    }

    public async Task RunAsync(CancellationToken cancellationToken, Action requestShutdown)
    {
        _hostState.UpdateMessage("Background host is running.");

        using var httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(5)
        };

        using var audioOutputDeviceService = new CoreAudioOutputDeviceService();
        var displaySwitchService = new DisplaySwitchService();
        var processWindowService = new ProcessWindowService();
        var steamWindowFocusService = new SteamWindowFocusService(processWindowService);
        var dataDirectory = Path.Combine(AppContext.BaseDirectory, "data");
        var apiSessionToken = LocalApiSession.GetOrCreate(
            Path.Combine(dataDirectory, "local-api-session.token"));
        var hltbService = new HltbService(
            new HltbSettingsStore(Path.Combine(dataDirectory, "hltb.json")));
        await using var discordService = new DiscordService(
            httpClient,
            new DiscordSettingsStore(Path.Combine(dataDirectory, "discord.json")));
        var autostartService = new WindowsAutostartService(
            SteamLoaderRuntime.AutostartValueName,
            "SteamLoader",
            "SteamTools");
        var shellService = new WindowsShellService();
        var devToolsClient = new SteamDevToolsClient(httpClient, DebugEndpoint);
        var steamInstallationService = new SteamInstallationService(
            new SteamInstallPathSettingsStore(Path.Combine(dataDirectory, "steam-install-path.json")),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam"));
        var storeSyncSettingsStore = new StoreSyncSettingsStore(
            Path.Combine(dataDirectory, "store-sync.json"));
        var storeSyncJournal = new StoreSyncJournal(
            Path.Combine(dataDirectory, "store-sync-journal.jsonl"));
        var storeSyncService = new StoreSyncService(
            storeSyncSettingsStore,
            new SteamShortcutFile(),
            new OmniLibraryArtworkPipeline(),
            shellService,
            steamInstallationService,
            devToolsClient,
            storeSyncJournal);
        using var omniLibraryMetadataService = new OmniLibraryGamePageMetadataService(
            storeSyncService.GetUnifySteamGame,
            Path.Combine(dataDirectory, "cache", "omnilibrary-game-pages.json"),
            settingsStore: storeSyncSettingsStore);
        var storeService = new StoreService(
            httpClient,
            new StoreSettingsStore(Path.Combine(dataDirectory, "store.json")),
            () => storeSyncService.GetSnapshot().SteamProfile,
            processWindowService,
            Path.Combine(dataDirectory, "cache", "store-artwork"));
        var artworkService = new SteamGridDbManualArtworkService(
            steamInstallationService,
            new ArtworkSettingsStore(Path.Combine(dataDirectory, "artwork.json")));
        var themesService = new ThemesService(httpClient, CssLoaderApiUri);
        using var performanceService = new TfsPerformanceService(
            new PerformanceSettingsStore(Path.Combine(dataDirectory, "performance.json")));
        performanceService.RestoreOverlayOnStartup();
        var handheldProfileNotificationService = new WindowsProfileNotificationService(dataDirectory);
        var handheldPerformanceService = new HandheldPerformanceService(
            dataDirectory,
            handheldProfileNotificationService);
        handheldPerformanceService.OemButtonPressed += binding =>
        {
            _ = ExecuteOemButtonActionAsync(
                binding,
                devToolsClient,
                steamWindowFocusService,
                dataDirectory,
                cancellationToken);
        };
        var handheldProfileCoordinator = new HandheldPerformanceProfileCoordinator(
            handheldPerformanceService,
            steamInstallationService.ResolveSteamRootPath(),
            handheldProfileNotificationService);
        var steamLoaderSettingsService = new SteamLoaderSettingsService(
            autostartService,
            shellService,
            Environment.ProcessPath
                ?? throw new InvalidOperationException("Unable to resolve the Tools for Steam executable path."),
            SteamLoaderRuntime.LegacyShellLaunchArguments,
            Path.Combine(dataDirectory, "tfs.json"));
        steamLoaderSettingsService.EnsureDefaultConsoleModeEnabled();
        await using var curtainService = new CurtainService(
            new CurtainSettingsStore(Path.Combine(dataDirectory, "curtain.json")),
            steamInstallationService,
            () => steamLoaderSettingsService.IsPluginEnabled("curtain"),
            windowHandle =>
            {
                processWindowService.ActivateWindow($"0x{windowHandle.ToInt64():X}");
                return true;
            });
        var pluginStoreService = new PluginStoreService(
            httpClient,
            steamLoaderSettingsService,
            Path.Combine(dataDirectory, "plugin-store"));
        var omniLibraryRefreshCoordinator = new OmniLibraryRefreshCoordinator(
            storeSyncService,
            () => steamLoaderSettingsService.IsPluginEnabled("omnilibrary"),
            message => AppendDiagnosticLog(
                Path.Combine(dataDirectory, "omnilibrary-refresh.log"),
                message));
        var omniLibraryInstallStateCoordinator = new OmniLibraryInstallStateCoordinator(
            storeSyncSettingsStore,
            () => steamLoaderSettingsService.IsPluginEnabled("omnilibrary"),
            (storeId, gameIds) =>
            {
                if (steamLoaderSettingsService.IsPluginEnabled("omnilibrary"))
                {
                    storeSyncService.QueueOmniLibraryLocalReconciliation(
                        storeId,
                        "omnilibrary-install-state",
                        gameIds);
                }
            },
            message => AppendDiagnosticLog(
                Path.Combine(dataDirectory, "omnilibrary-install-state.log"),
                message));
        var storeSyncAutomationService = new StoreSyncAutomationService(
            storeSyncService,
            () => steamLoaderSettingsService.IsPluginEnabled("store-sync"),
            () => steamLoaderSettingsService.IsPluginEnabled("omnilibrary"),
            omniLibraryRefreshCoordinator.RequestCheck,
            omniLibraryInstallStateCoordinator.RequestCheck);
        var frontendComponentService = new SteamFrontendComponentService(devToolsClient);
        var shellVisibilityService = new WindowsShellVisibilityService();
        var shellGuardService = new ConsoleModeShellGuardService(
            devToolsClient,
            steamLoaderSettingsService,
            shellVisibilityService);
        var executablePath =
            Environment.ProcessPath
            ?? throw new InvalidOperationException("Unable to resolve the Tools for Steam executable path.");
        var steamClientLaunchService = new SteamClientLaunchService(
            httpClient,
            DebugEndpoint,
            steamInstallationService,
            isHandheld: HandheldDeviceCatalog.IsSupported(HandheldDeviceCatalog.Detect()));
        var powerActionService = new PowerActionService(
            steamClientLaunchService,
            shellService,
            executablePath,
            SteamLoaderRuntime.BackgroundArgument,
            shellVisibilityService);
        var gamepadHelperTaskService = new GamepadHelperScheduledTaskService(
            executablePath,
            AppContext.BaseDirectory);
        var gamepadHelperSupervisor = new GamepadHelperSupervisor(
            gamepadHelperTaskService,
            Path.Combine(dataDirectory, "gamepad-helper-watchdog.log"));
        var releaseUpdateService = new ReleaseUpdateService();
        var nvidiaDriverUpdateService = new NvidiaDriverUpdateService();
        var windowsSystemUpdateService = new WindowsSystemUpdateService();
        var hdrDisplayService = new HdrDisplayService();
        using var bluetoothDeviceService = new BluetoothDeviceService();
        var liveUpdateHub = new QuickAccessLiveUpdateHub();
        var storePriceNotificationService = new StorePriceNotificationService();
        storeService.PriceAlertReached += notification =>
        {
            if (liveUpdateHub.HasSubscribers)
            {
                liveUpdateHub.Publish(
                    "notifications.show",
                    new
                    {
                        title = notification.Title,
                        message = notification.Message,
                        level = "success",
                        durationMs = 9000,
                        actionUrl = notification.DealUrl,
                        actionLabel = "Open deal"
                    });
                return;
            }

            storePriceNotificationService.Show(notification, storeService.OpenDeal);
        };
        var externalGameQuickAccessService = new ExternalGameQuickAccessService(
            storeSyncService,
            processWindowService,
            steamWindowFocusService,
            devToolsClient,
            liveUpdateHub,
            Path.Combine(dataDirectory, "external-game-quick-access.log"));
        var sharedScript = string.Join(
            Environment.NewLine,
            EmbeddedAssetReader.ReadText("Assets/quickaccess-shell.js"),
            // TFS Curtain's launch hook and editor route live next to
            // SteamClient and Steam's React in the shared context.
            EmbeddedAssetReader.ReadText("Assets/curtain-core.js"),
            // TFS Trailers: game page trailer player and its settings route.
            EmbeddedAssetReader.ReadText("Assets/trailer-core.js"),
            // HowLongToBeat row on the game page (patches Steam's app route).
            EmbeddedAssetReader.ReadText("Assets/hltb-core.js"),
            // OmniLibrary download row on the game page, right below Play
            // (after hltb-core so it wraps outermost and sits above HLTB).
            EmbeddedAssetReader.ReadText("Assets/download-core.js"),
            // OmniLibrary install page (/tfs/install/:appId): location,
            // language and DLC before a first Epic or GOG download.
            EmbeddedAssetReader.ReadText("Assets/install-options.js"),
            // OmniLibrary store tabs as Steam's own Library tabs (patches the
            // /library route and splices the tabs into Steam's tab list).
            EmbeddedAssetReader.ReadText("Assets/omnilibrary-tabs-core.js"),
            // Library Tabs: custom tabs with filters, Steam tabs hidden or
            // reordered (idea from TabMaster); arranged inside the splice above.
            EmbeddedAssetReader.ReadText("Assets/library-tabs-core.js"),
            // TFS Overture: game page theme music and its settings route.
            EmbeddedAssetReader.ReadText("Assets/overture-core.js"),
            // TFS Metadata: per-game metadata editor route (/tfs/metadata/:appId).
            EmbeddedAssetReader.ReadText("Assets/metadata-editor.js"),
            // TFS Artworks page (/tfs/artworks/:appId).
            EmbeddedAssetReader.ReadText("Assets/artwork-picker.js"),
            // TFS section in Steam's own Performance tab (core.qam.patchTab).
            EmbeddedAssetReader.ReadText("Assets/perf-tab.js"),
            // Battery, temperatures (Performance tab), Wi-Fi and Bluetooth (Quick Settings tab).
            EmbeddedAssetReader.ReadText("Assets/system-info-tab.js"),
            // TFS Popups: hands Steam's toasts to the TFS overlay (settings: Quick Access plugin).
            // It also retires the removed notification-scale.js / menu-scale.js.
            EmbeddedAssetReader.ReadText("Assets/popups-core.js"),
            // Controller intro video (/tfs/intro): once after installation, replay from Settings.
            EmbeddedAssetReader.ReadText("Assets/intro-video.js"),
            // SaveOverlay: brings Big Picture to the front when its STEAM menu or
            // Quick Access opens while another window is active.
            EmbeddedAssetReader.ReadText("Assets/save-overlay.js"));
        var popupScript = string.Join(
            Environment.NewLine,
            EmbeddedAssetReader.ReadText("Assets/st-frontend-lib.js"),
            EmbeddedAssetReader.ReadText("Assets/quickaccess-popup.js"),
            // Window bridge: Steam keyboard for every text field + core.css (tfs-core).
            EmbeddedAssetReader.ReadText("Assets/window-bridge.js"));
        var themeSurfaceScript = string.Join(
            Environment.NewLine,
            EmbeddedAssetReader.ReadText("Assets/theme-surface.js"),
            EmbeddedAssetReader.ReadText("Assets/hltb-surface.js"),
            EmbeddedAssetReader.ReadText("Assets/omnilibrary-tab-topology.js"),
            EmbeddedAssetReader.ReadText("Assets/library-tabs.js"),
            EmbeddedAssetReader.ReadText("Assets/xbox-library-surface.js"),
            EmbeddedAssetReader.ReadText("Assets/omnilibrary-metadata-surface.js"),
            EmbeddedAssetReader.ReadText("Assets/curtain-surface.js"),
            EmbeddedAssetReader.ReadText("Assets/artwork-surface.js"),
            EmbeddedAssetReader.ReadText("Assets/store-overlay.js"),
            EmbeddedAssetReader.ReadText("Assets/window-bridge.js"));
        var frontendBundles = new FrontendBundleRegistry(ApiBaseUri, apiSessionToken);
        var sharedBundle = frontendBundles.AddScript(
            "shared",
            "__steamLoaderSharedScriptVersion",
            sharedScript);
        var popupBundle = frontendBundles.AddScript(
            "quickaccess",
            "__steamLoaderPopupScriptVersion",
            popupScript);
        var themeSurfaceBundle = frontendBundles.AddScript(
            "surfaces",
            "__steamLoaderThemeSurfaceScriptVersion",
            themeSurfaceScript);
        // Steam's menu popups only get theming (and the curtain, which owns
        // its own window handling); everything else runs in Big Picture.
        var menuSurfaceBundle = frontendBundles.AddScript(
            "surfaces-menu",
            "__steamLoaderMenuSurfaceScriptVersion",
            string.Join(
                Environment.NewLine,
                EmbeddedAssetReader.ReadText("Assets/theme-surface.js"),
                EmbeddedAssetReader.ReadText("Assets/curtain-surface.js"),
                // These three retire themselves outside Big Picture; loading
                // them here stops copies an older build left in menu windows.
                EmbeddedAssetReader.ReadText("Assets/library-tabs.js"),
                EmbeddedAssetReader.ReadText("Assets/xbox-library-surface.js"),
                EmbeddedAssetReader.ReadText("Assets/store-overlay.js"),
                EmbeddedAssetReader.ReadText("Assets/window-bridge.js")));
        var coreBundle = frontendBundles.AddModule(
            "tfs-core",
            "__tfsCoreVersion",
            EmbeddedAssetReader.ReadText("Assets/tfs-core.mjs"));
        var storeBundle = frontendBundles.AddModule(
            "tfs-store",
            "__tfsStoreVersion",
            EmbeddedAssetReader.ReadText("Assets/tfs-store.mjs"));
        // CSS Loader Theme Store pages (DeckThemes previews), also on tfs-core.
        var themesStoreBundle = frontendBundles.AddModule(
            "tfs-themes-store",
            "__tfsThemesStoreVersion",
            EmbeddedAssetReader.ReadText("Assets/tfs-themes-store.mjs"));
        // Discord Web as a Big Picture page (Steam BrowserView), also on tfs-core.
        var discordBundle = frontendBundles.AddModule(
            "tfs-discord",
            "__tfsDiscordVersion",
            EmbeddedAssetReader.ReadText("Assets/tfs-discord.mjs"));

        var appStartService = new AppStartService(
            Path.Combine(dataDirectory, "app-start.json"),
            processWindowService);
        var autoSisirService = new AutoSisirService(
            new AutoSisirSettingsStore(Path.Combine(dataDirectory, "auto-sisr.json")),
            storeSyncService,
            Path.Combine(dataDirectory, "auto-sisr.log"),
            () => steamLoaderSettingsService.IsPluginEnabled("auto-sisr"));
        var smartHomeService = new SmartHomeService(
            httpClient,
            new SmartHomeSettingsStore(Path.Combine(dataDirectory, "smart-home.json")));
        var liveStatePublisher = new QuickAccessLiveStatePublisher(
            liveUpdateHub,
            processWindowService,
            storeSyncService,
            () => steamLoaderSettingsService.IsPluginEnabled("store-sync"),
            smartHomeService,
            handheldPerformanceService,
            () => steamLoaderSettingsService.IsPluginEnabled("smart-home"),
            discordService,
            () => steamLoaderSettingsService.IsPluginEnabled("discord"));
        // Xbox button: no Game Bar over Big Picture, Game Bar in Xbox / MS Store games.
        using var gameBarControllerAutomation = new GameBarControllerAutomationService(
            steamLoaderSettingsService.IsGameBarControllerAutomationEnabled,
            () => SteamBigPictureForegroundDetector.FindGamepadUiWindows().Count > 0,
            Path.Combine(dataDirectory, "gamebar-controller-original.json"),
            message => AppendDiagnosticLog(Path.Combine(dataDirectory, "gamebar-controller.log"), message));
        using var hidMenuButtonMonitor = new HidMenuButtonMonitor();
        hidMenuButtonMonitor.ReportObserved += handheldPerformanceService.ObserveOemInput;
        var controllerShortcutService = new ControllerShortcutService(
            isEnabled: () => !gamepadHelperSupervisor.IsHelperRunning,
            isBigPictureForeground: SteamBigPictureForegroundDetector.IsBigPictureForeground,
            isGameInForeground: () =>
                !gamepadHelperSupervisor.IsHelperRunning &&
                PerformanceForegroundTargetResolver.TryResolve() is not null,
            isHidMenuButtonDown: () => hidMenuButtonMonitor.IsMenuDown,
            openSteamMenuAsync: () => devToolsClient.TryOpenSteamMenuAsync(cancellationToken),
            openQuickAccessMenuAsync: () => devToolsClient.TryOpenQuickAccessMenuAsync(cancellationToken),
            sendControlDigitAsync: digit => devToolsClient.SendControlDigitShortcutAsync(digit, cancellationToken),
            diagnosticLog: message => AppendDiagnosticLog(
                Path.Combine(dataDirectory, "controller-shortcuts.log"),
                message),
            isHidBackButtonDown: () => hidMenuButtonMonitor.IsBackDown,
            tryOpenExternalGameQuickAccessAsync: () =>
                externalGameQuickAccessService.TryOpenForForegroundGameAsync(cancellationToken),
            settingsProvider: steamLoaderSettingsService.GetControllerShortcutSettings,
            hidControllerButtonMasksProvider: () => hidMenuButtonMonitor.ControllerButtonMasks,
            openInGameOverlayAsync: () =>
                devToolsClient.TryOpenInGameOverlayAsync(quickAccess: false, cancellationToken),
            openInGameQuickAccessAsync: () =>
                devToolsClient.TryOpenInGameOverlayAsync(quickAccess: true, cancellationToken));

        // TFS Popups: overlay + shell-mode volume indicator (Windows calls back on changes only).
        using var popupService = new Infrastructure.Popups.PopupService(
            dataDirectory,
            () => steamLoaderSettingsService.IsPluginEnabled("popups"),
            steamLoaderSettingsService.GetNotificationScalePercent);
        _ = Task.Run(popupService.Start, cancellationToken);
        using var egpuService = new Infrastructure.Egpu.EgpuService(
            dataDirectory,
            displaySwitchService,
            steamInstallationService.ResolveSteamRootPath,
            () => steamLoaderSettingsService.IsPluginEnabled("egpu"),
            message => AppendDiagnosticLog(Path.Combine(dataDirectory, "egpu.log"), message));

        var overtureService = new Infrastructure.Overture.OvertureService(
            new Infrastructure.Overture.OvertureSettingsStore(Path.Combine(dataDirectory, "overture.json")),
            Path.Combine(dataDirectory, "overture"));
        await using var apiServer = new SteamLoaderApiServer(
            audioOutputDeviceService,
            displaySwitchService,
            processWindowService,
            artworkService,
            curtainService,
            autoSisirService,
            appStartService,
            hltbService,
            storeService,
            storeSyncService,
            omniLibraryMetadataService,
            themesService,
            performanceService,
            handheldPerformanceService,
            steamLoaderSettingsService,
            pluginStoreService,
            powerActionService,
            releaseUpdateService,
            nvidiaDriverUpdateService,
            windowsSystemUpdateService,
            hdrDisplayService,
            bluetoothDeviceService,
            frontendComponentService,
            devToolsClient,
            smartHomeService,
            discordService,
            externalGameQuickAccessService,
            () => ControllerShortcutService.ReadPressedButtonIds(
                ControllerShortcutService.ReadConnectedControllerButtonMasks()
                    .Concat(hidMenuButtonMonitor.ControllerButtonMasks)
                    .Distinct()
                    .ToArray(),
                hidMenuButtonMonitor.IsBackDown,
                hidMenuButtonMonitor.IsMenuDown),
            ApiBaseUri,
            apiSessionToken,
            _hostState,
            liveUpdateHub,
            requestShutdown)
        {
            FrontendBundles = frontendBundles,
            Trailers = new Infrastructure.Trailers.TrailerService(
                httpClient,
                new Infrastructure.Trailers.TrailerSettingsStore(Path.Combine(dataDirectory, "trailers.json")),
                youtube: new Infrastructure.Trailers.TrailerYoutubeSource(overtureService.Youtube)),
            Overture = overtureService,
            ArtworkPicker = new ArtworkPickerService(
                artworkService,
                new SteamOfficialArtworkService(httpClient),
                httpClient,
                Path.Combine(dataDirectory, "artwork-matches.json"))
            {
                StoreArtwork = new StoreArtworkCatalog(httpClient),
                ResolveOmniLibraryGame = appId =>
                {
                    if (appId is <= 0 or > uint.MaxValue)
                    {
                        return null;
                    }

                    var detail = storeSyncService.GetUnifySteamGame((uint)appId);
                    return detail.Game is { } omniGame && !string.IsNullOrWhiteSpace(detail.StoreId)
                        ? (detail.StoreId, omniGame.Id, omniGame.ImageUrl)
                        : null;
                },
            },
            PerfTab = new Infrastructure.PerfTab.PerfTabService(
                performanceService,
                displaySwitchService,
                handheldPerformanceService,
                dataDirectory),
            LosslessScaling = new Infrastructure.PerfTab.LosslessScalingService(),
            QuickSettings = new Infrastructure.PerfTab.QuickSettingsService(
                audioOutputDeviceService,
                displaySwitchService,
                hdrDisplayService),
            SystemInfo = new SystemInfoServices(
                new Infrastructure.SystemInfo.SystemSensorReader(),
                new Infrastructure.SystemInfo.WifiService(
                    message => AppendDiagnosticLog(Path.Combine(dataDirectory, "system-info.log"), message)),
                bluetoothDeviceService),
            Popups = popupService,
            DiscordWeb = new DiscordWebBridge(
                devToolsClient,
                message => AppendDiagnosticLog(Path.Combine(dataDirectory, "discord-web.log"), message)),
            StartupApps = new Infrastructure.SystemTools.WindowsStartupAppsService(
                message => AppendDiagnosticLog(Path.Combine(dataDirectory, "startup-apps.log"), message)),
            SaveOverlay = new SaveOverlayService(
                steamLoaderSettingsService.IsSaveOverlayEnabled,
                Path.Combine(dataDirectory, "save-overlay.log")),
            SetSaveOverlayEnabled = steamLoaderSettingsService.SetSaveOverlay,
            Egpu = egpuService,
            LibraryTabsConfigPath = Path.Combine(dataDirectory, "library-tabs.json")
        };

        var injector = new QuickAccessShellInjector(
            devToolsClient,
            frontendBundles,
            steamClientLaunchService,
            sharedBundle,
            popupBundle,
            themeSurfaceBundle,
            coreBundle,
            _hostState,
            message => AppendDiagnosticLog(
                Path.Combine(dataDirectory, "frontend-loader.log"),
                message),
            menuSurfaceBundle,
            storeBundle,
            [themesStoreBundle, discordBundle]);

        await apiServer.StartAsync(cancellationToken);
        egpuService.Start();
        _ = themesService.StartBackendOnStartupAsync();
        using var shellGuardCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var shellGuardTask = shellGuardService.RunAsync(shellGuardCts.Token);
        var xboxModeConflictTask = new XboxModeConflictNotifier(
            steamLoaderSettingsService,
            liveUpdateHub).RunAsync(shellGuardCts.Token);
        using var autoSisirCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var autoSisirTask = autoSisirService.RunAsync(autoSisirCts.Token);
        using var storeSyncAutomationCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var storeSyncAutomationTask = storeSyncAutomationService.RunAsync(storeSyncAutomationCts.Token);
        // Epic and GOG games update on their own (per-store switch in OmniLibrary).
        var omniLibraryAutoUpdateTask = new OmniLibraryAutoUpdateService(
            () => storeSyncService.GetUnifySteamState().UnifySteam,
            (storeId, gameId) => (apiServer.TryStartAutomaticUpdate(storeId, gameId, out var message), message),
            () => steamLoaderSettingsService.IsPluginEnabled("omnilibrary"),
            log: message => AppendDiagnosticLog(
                Path.Combine(dataDirectory, "omnilibrary-refresh.log"),
                message)).RunAsync(storeSyncAutomationCts.Token);
        using var storeRefreshCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var storeRefreshTask = storeService.RunRefreshLoopAsync(
            static () => true,
            storeRefreshCts.Token);
        using var liveStatePublisherCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var liveStatePublisherTask = liveStatePublisher.RunAsync(liveStatePublisherCts.Token);
        using var gamepadHelperSupervisorCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var gamepadHelperSupervisorTask = gamepadHelperSupervisor.RunAsync(gamepadHelperSupervisorCts.Token);
        using var controllerShortcutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var controllerShortcutTask = controllerShortcutService.RunAsync(controllerShortcutCts.Token);
        using var handheldProfileCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var handheldProfileTask = handheldProfileCoordinator.RunAsync(handheldProfileCts.Token);
        using var omniLibraryRefreshCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var omniLibraryRefreshTask = omniLibraryRefreshCoordinator.RunAsync(
            omniLibraryRefreshCts.Token);
        using var omniLibraryDownloadPowerCts =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // Existing transfers are user operations, not UI state. They recover
        // even if OmniLibrary was disabled before TFS/Windows restarted.
        UnifySteamLauncher.ResumeInterruptedDownloads();
        var omniLibraryDownloadPowerTask =
            OmniLibraryDownloadSleepBlocker.RunStatusMonitorAsync(
                omniLibraryDownloadPowerCts.Token);
        using var omniLibraryInstallStateCts =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var omniLibraryInstallStateTask = omniLibraryInstallStateCoordinator.RunAsync(
            omniLibraryInstallStateCts.Token);

        try
        {
            await injector.RunAsync(cancellationToken);
        }
        finally
        {
            await omniLibraryInstallStateCts.CancelAsync();
            try
            {
                await omniLibraryInstallStateTask;
            }
            catch (OperationCanceledException)
            {
            }

            await omniLibraryDownloadPowerCts.CancelAsync();
            try
            {
                await omniLibraryDownloadPowerTask;
            }
            catch (OperationCanceledException)
            {
            }

            await omniLibraryRefreshCts.CancelAsync();
            try
            {
                await omniLibraryRefreshTask;
            }
            catch (OperationCanceledException)
            {
            }

            await handheldProfileCts.CancelAsync();
            try
            {
                await handheldProfileTask;
            }
            catch (OperationCanceledException)
            {
            }

            await liveStatePublisherCts.CancelAsync();
            try
            {
                await liveStatePublisherTask;
            }
            catch (OperationCanceledException)
            {
            }

            await gamepadHelperSupervisorCts.CancelAsync();
            try
            {
                await gamepadHelperSupervisorTask;
            }
            catch (OperationCanceledException)
            {
            }

            await controllerShortcutCts.CancelAsync();
            try
            {
                await controllerShortcutTask;
            }
            catch (OperationCanceledException)
            {
            }

            await storeSyncAutomationCts.CancelAsync();
            try
            {
                await storeSyncAutomationTask;
                await omniLibraryAutoUpdateTask;
            }
            catch (OperationCanceledException)
            {
            }

            await storeRefreshCts.CancelAsync();
            try
            {
                await storeRefreshTask;
            }
            catch (OperationCanceledException)
            {
            }

            await autoSisirCts.CancelAsync();
            try
            {
                await autoSisirTask;
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                autoSisirService.Stop();
            }

            await shellGuardCts.CancelAsync();
            try
            {
                await shellGuardTask;
            }
            catch (OperationCanceledException)
            {
            }

            try
            {
                await xboxModeConflictTask;
            }
            catch (OperationCanceledException)
            {
            }

            _hostState.UpdateMessage("Background host stopped.");
            await apiServer.StopAsync();
        }
    }

    private static void AppendDiagnosticLog(string path, string message)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.AppendAllText(
                path,
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}");
        }
        catch
        {
        }
    }

    private static async Task ExecuteOemButtonActionAsync(
        HandheldOemButtonBinding binding,
        SteamDevToolsClient devToolsClient,
        SteamWindowFocusService steamWindowFocusService,
        string dataDirectory,
        CancellationToken cancellationToken)
    {
        try
        {
            var delivery = "local";
            switch (binding.ActionId)
            {
                case "steam-menu":
                    var steamMenuDirect = await devToolsClient.TryOpenSteamMenuAsync(cancellationToken);
                    var steamMenuDelivered = steamMenuDirect ||
                        await devToolsClient.SendControlDigitShortcutAsync(1, cancellationToken);
                    if (!steamMenuDelivered)
                    {
                        throw new InvalidOperationException("Steam did not accept the Steam Menu command.");
                    }
                    delivery = steamMenuDirect ? "steam-direct" : "steam-ctrl-1";
                    break;
                case "quick-access":
                    var quickAccessDirect = await devToolsClient.TryOpenQuickAccessMenuAsync(cancellationToken);
                    var quickAccessDelivered = quickAccessDirect ||
                        await devToolsClient.SendControlDigitShortcutAsync(2, cancellationToken);
                    if (!quickAccessDelivered)
                    {
                        throw new InvalidOperationException("Steam did not accept the Quick Access command.");
                    }
                    delivery = quickAccessDirect ? "steam-direct" : "steam-ctrl-2";
                    break;
                case "focus-steam":
                    delivery = await steamWindowFocusService.FocusSteamWindowAsync(cancellationToken);
                    break;
                case "escape":
                    HandheldSystemControlService.SendOemKeyboardShortcut("ESC");
                    break;
                case "alt-tab":
                    HandheldSystemControlService.SendOemKeyboardShortcut("ALT+TAB");
                    break;
                case "xbox-game-bar":
                    HandheldSystemControlService.SendOemKeyboardShortcut("WIN+G");
                    break;
                case "task-manager":
                    HandheldSystemControlService.SendOemKeyboardShortcut("CTRL+SHIFT+ESC");
                    break;
                case "custom-shortcut":
                    HandheldSystemControlService.SendOemKeyboardShortcut(binding.CustomShortcut);
                    break;
            }

            AppendDiagnosticLog(
                Path.Combine(dataDirectory, "handheld-oem-buttons.log"),
                $"button={binding.ButtonId} action={binding.ActionId} delivery={delivery} input={binding.InputCode}");
        }
        catch (Exception exception)
        {
            AppendDiagnosticLog(
                Path.Combine(dataDirectory, "handheld-oem-buttons.log"),
                $"button={binding.ButtonId} action={binding.ActionId} failed={exception.GetType().Name}:{exception.Message}");
        }
    }

}
