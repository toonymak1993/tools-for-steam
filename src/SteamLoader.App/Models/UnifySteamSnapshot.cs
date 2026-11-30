namespace SteamLoader.App.Models;

public sealed record UnifySteamSnapshot(
    string StatusText,
    string DetailText,
    DateTimeOffset? LastRefreshedAtUtc,
    IReadOnlyList<UnifySteamStoreState> Stores)
{
    public OmniLibraryGameDataState GameData { get; init; } =
        OmniLibraryGameDataState.Disabled;

    public bool WatchersActive { get; init; }

    public int WatcherCount { get; init; }

    public OmniLibraryActivityState Activity { get; init; } = OmniLibraryActivityState.Idle;
}

public sealed record OmniLibraryGameDataState(
    bool Enabled,
    int EnabledProviderCount,
    int ConfiguredProviderCount,
    IReadOnlyList<OmniLibraryGameDataProviderState> Providers)
{
    public static OmniLibraryGameDataState Disabled { get; } =
        new(false, 0, 0, []);
}

public sealed record OmniLibraryGameDataProviderState(
    string Id,
    string Title,
    string Description,
    bool RuntimeAvailable,
    bool Enabled,
    bool Configured,
    string Status,
    string Detail,
    string ConnectionStatus,
    string ConnectionDetail,
    DateTimeOffset? ConnectionCheckedAtUtc,
    string SetupKind,
    string CredentialPreview,
    string AccountName,
    string AccountId,
    string Region,
    string Locale,
    string DataPath,
    IReadOnlyList<string> Capabilities,
    IReadOnlyList<string> StoreIds);

public sealed record UnifySteamStateSnapshot(
    long Revision,
    DateTimeOffset GeneratedAtUtc,
    UnifySteamSnapshot UnifySteam);

public sealed record UnifySteamLibrarySummarySnapshot(
    long Revision,
    bool PluginEnabled,
    IReadOnlyList<UnifySteamLibraryStoreSummary> Stores);

public sealed record UnifySteamLibraryStoreSummary(
    string Id,
    bool Enabled,
    bool ReadyForLibraryTab,
    bool XboxCloudGamingEnabled,
    int AvailableCount,
    IReadOnlyList<uint> AppIds,
    IReadOnlyList<uint> InstalledAppIds,
    IReadOnlyList<uint> CloudAppIds)
{
    public string Title { get; init; } = string.Empty;

    public bool SupportsUninstall { get; init; }

    public IReadOnlyList<UnifySteamLibraryTabSummary> LibraryTabs { get; init; } = [];

    public IReadOnlyList<uint> ActiveDownloadAppIds { get; init; } = [];

    public IReadOnlyList<uint> RepairableAppIds { get; init; } = [];

    public IReadOnlyList<OmniLibraryRomSystemState> RomSystems { get; init; } = [];
}

public sealed record UnifySteamLibraryTabSummary(
    string Id,
    string Title,
    string Filter,
    bool RequiresCloudSource);

public sealed record UnifySteamGameDetailSnapshot(
    long Revision,
    string StoreId,
    UnifySteamGameState? Game);

public sealed record OmniLibraryGameArtworkRepairResult(
    uint SteamAppId,
    string StoreId,
    string GameId,
    string Title,
    bool Queued,
    IReadOnlyList<string> MissingArtworkSlots,
    string Message);

public sealed record OmniLibraryArtworkReloadResult(
    bool Queued,
    int QueuedTitleCount,
    int StoreCount,
    string Message);

public sealed record OmniLibraryDownloadCenterSnapshot(
    long Revision,
    DateTimeOffset GeneratedAtUtc,
    IReadOnlyList<OmniLibraryDownloadCenterEntry> Entries);

public sealed record OmniLibraryDownloadCenterEntry(
    string StoreId,
    string StoreTitle,
    string GameId,
    string GameTitle,
    uint SteamAppId,
    bool Installed,
    string Status,
    int ProgressPercent,
    string DetailText,
    DateTimeOffset UpdatedAtUtc,
    long DownloadedBytes,
    long TotalBytes,
    double DownloadBytesPerSecond,
    double DecompressedBytesPerSecond,
    double DiskWriteBytesPerSecond,
    double DiskReadBytesPerSecond,
    int Attempt,
    string TransferOwner,
    bool ManagedByToolsForSteam,
    bool CanPause,
    bool CanResume,
    bool CanCancel,
    bool CanStopTracking,
    bool CanDismiss,
    bool CanPlay,
    bool CanManageExternally,
    bool CanRetryUninstall,
    bool IsStalled,
    bool CatalogEntryAvailable);

public sealed record OmniLibraryStoreCheckResult(
    string StoreId,
    bool Checked,
    bool Succeeded,
    bool CatalogChanged,
    bool StateChanged,
    string Detail);

public sealed record OmniLibrarySyncHealthState(
    DateTimeOffset? LastLocalCheckAtUtc,
    DateTimeOffset? LastRemoteCheckAtUtc,
    DateTimeOffset? LastRemoteSuccessAtUtc,
    DateTimeOffset? NextRemoteCheckAtUtc,
    string Trigger,
    string Detail)
{
    public static OmniLibrarySyncHealthState Empty { get; } =
        new(null, null, null, null, string.Empty, string.Empty);

    /// <summary>A remote catalog check of this store is running right now.</summary>
    public bool CheckRunning { get; init; }

    public DateTimeOffset? CheckStartedAtUtc { get; init; }
}

/// <summary>
/// What OmniLibrary's background work is doing across all stores, for the
/// Status page: paused for a running game, and the shortcut/artwork queue.
/// </summary>
public sealed record OmniLibraryActivityState(
    bool BackgroundPaused,
    string PauseReason,
    DateTimeOffset? ResumeAtUtc,
    bool ShortcutSyncRunning,
    string ShortcutSyncStoreId,
    int QueuedShortcutSyncCount)
{
    public static OmniLibraryActivityState Idle { get; } =
        new(false, string.Empty, null, false, string.Empty, 0);
}

public sealed record UnifySteamStoreState(
    string Id,
    string Title,
    bool Enabled,
    bool ToolDetected,
    bool AuthConfigured,
    bool AuthReady,
    bool CanRefresh,
    bool ReadyForLibraryTab,
    bool SteamRestartRequired,
    string PreparationStatus,
    string PreparationDetail,
    int PreparationCompletedCount,
    int PreparationTotalCount,
    bool SupportsManualCodeAuth,
    bool XboxPcGamePassEnabled,
    bool XboxCloudGamingEnabled,
    string StatusText,
    string DetailText,
    string AccountName,
    string InstallPath,
    DateTimeOffset? RefreshedAtUtc,
    int InstalledCount,
    int AvailableCount,
    IReadOnlyList<UnifySteamGameState> Games)
{
    public OmniLibraryLifecycleSnapshot Lifecycle { get; init; } =
        OmniLibraryLifecycleSnapshot.Disabled;

    public IReadOnlyList<string> Capabilities { get; init; } = [];

    public IReadOnlyList<UnifySteamLibraryTabSummary> LibraryTabs { get; init; } = [];

    public int DownloadWorkers { get; init; } = 16;

    public int DownloadTimeoutSeconds { get; init; } = 60;

    public bool GogDlcEnabled { get; init; } = true;

    public bool GogGalaxyLaunchEnabled { get; init; }

    /// <summary>Epic and GOG: installed games update on their own.</summary>
    public bool AutoUpdateGames { get; init; }

    /// <summary>Emulation library: install emulators automatically once a system has ROMs.</summary>
    public bool AutoInstallEmulators { get; init; }

    /// <summary>Emulation library: also import ROMs from ORBIT's ROM folders.</summary>
    public bool ImportOrbitRoms { get; init; }

    /// <summary>Emulation library: also import installed emulators' game folders and lists.</summary>
    public bool ImportEmulatorLibraries { get; init; }

    /// <summary>Emulation library: ORBIT's ROM folder exists on this PC.</summary>
    public bool OrbitRomsAvailable { get; init; }

    /// <summary>Emulation library: folder TFS installs emulators into.</summary>
    public string EmulatorFolderPath { get; init; } = string.Empty;

    public bool AchievementsEnabled { get; init; } = true;

    public bool AchievementProviderConfigured { get; init; }

    public string AchievementProviderName { get; init; } = string.Empty;

    public string AchievementProviderDetail { get; init; } = string.Empty;

    public string AchievementCredentialPreview { get; init; } = string.Empty;

    public IReadOnlyList<OmniLibraryRomSystemState> RomSystems { get; init; } = [];

    public string ToolPath { get; init; } = string.Empty;

    public OmniLibrarySyncHealthState SyncHealth { get; init; } =
        OmniLibrarySyncHealthState.Empty;
}

public sealed record OmniLibraryRomSystemState(
    string Id,
    string Title,
    string EmulatorTitle,
    int GameCount,
    string IconId,
    IReadOnlyList<uint> AppIds)
{
    public string EmulatorPath { get; init; } = string.Empty;

    public string ExecutableName { get; init; } = string.Empty;

    public string FolderPath { get; init; } = string.Empty;

    public bool EmulatorDetected { get; init; }

    public bool Fullscreen { get; init; } = true;

    /// <summary>Emulator that starts this system's games now (empty when none is ready).</summary>
    public string EmulatorId { get; init; } = string.Empty;

    /// <summary>The user's choice; empty means automatic.</summary>
    public string SelectedEmulatorId { get; init; } = string.Empty;

    /// <summary>Emulator TFS installs for this system when none is ready.</summary>
    public string InstallEmulatorId { get; init; } = string.Empty;

    public string InstallEmulatorTitle { get; init; } = string.Empty;

    public bool CanInstallEmulator { get; init; }

    public string InstallState { get; init; } = "idle";

    public int InstallProgressPercent { get; init; }

    public string InstallMessage { get; init; } = string.Empty;

    /// <summary>The emulator in use needs BIOS/firmware files TFS cannot provide.</summary>
    public bool FirmwareRequired { get; init; }

    public bool Experimental { get; init; }

    public IReadOnlyList<OmniLibraryRomEmulatorOption> Emulators { get; init; } = [];
}

public sealed record OmniLibraryRomEmulatorOption(
    string Id,
    string Title,
    bool Installed,
    bool CanInstall);

public sealed record OmniLibraryLifecycleSnapshot(
    string Authentication,
    string Catalog,
    string Shortcuts,
    string Artwork,
    string FailureScope,
    string FailureDetail)
{
    public static OmniLibraryLifecycleSnapshot Disabled { get; } =
        new("disabled", "idle", "idle", "idle", string.Empty, string.Empty);
}

public sealed record UnifySteamGameState(
    string Id,
    string Title,
    bool Installed,
    bool CloudPlayable,
    bool SyncedToSteam,
    string StatusText,
    string DetailText,
    string ImageUrl,
    string InstallPath,
    string ExecutablePath,
    string Version,
    uint SteamAppId,
    UnifySteamDownloadState Download)
{
    public string DeliveryProvider { get; init; } = string.Empty;

    public string ProviderDisplayName { get; init; } = string.Empty;

    public bool RequiresAccountLink { get; init; }

    public bool RequiresExternalLauncher { get; init; }

    public bool CanInstallDirectly { get; init; } = true;

    public string ExternalAction { get; init; } = string.Empty;

    public bool SupportsCloudSaves { get; init; }

    public bool IsPreloaded { get; init; }

    public bool UpdateAvailable { get; init; }

    public string StoreTitleId { get; init; } = string.Empty;

    public string StoreNamespace { get; init; } = string.Empty;

    public string PlatformId { get; init; } = string.Empty;

    public string PlatformTitle { get; init; } = string.Empty;

    public string RomPath { get; init; } = string.Empty;
}

public sealed record UnifySteamDownloadState(
    string Status,
    int ProgressPercent,
    string DetailText,
    long DownloadedBytes,
    long TotalBytes,
    double DownloadBytesPerSecond,
    double DecompressedBytesPerSecond,
    double DiskWriteBytesPerSecond,
    double DiskReadBytesPerSecond,
    int Attempt);
