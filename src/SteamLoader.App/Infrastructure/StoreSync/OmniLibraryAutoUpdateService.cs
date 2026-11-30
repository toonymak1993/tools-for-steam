using SteamLoader.App.Models;

namespace SteamLoader.App.Infrastructure.StoreSync;

/// <summary>
/// Automatic updates for installed Epic and GOG games, like the stores' own
/// launchers. Every few minutes it starts at most one update, through the
/// same path as the game page's Update button, and only while no game runs
/// and no other OmniLibrary transfer is active. A game whose update failed
/// is not retried automatically for that installed version; its Update
/// button stays available.
/// </summary>
internal sealed class OmniLibraryAutoUpdateService
{
    internal static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(3);
    internal static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(5);

    private static readonly string[] IdleStatuses = ["", "idle", "completed", "canceled"];

    private readonly Func<UnifySteamSnapshot?> _getState;
    private readonly Func<string, string, (bool Started, string Message)> _startUpdate;
    private readonly Func<bool> _isEnabled;
    private readonly Func<bool> _isGameActive;
    private readonly Action<string> _log;
    private readonly HashSet<string> _attempted = new(StringComparer.OrdinalIgnoreCase);

    public OmniLibraryAutoUpdateService(
        Func<UnifySteamSnapshot?> getState,
        Func<string, string, (bool Started, string Message)> startUpdate,
        Func<bool> isEnabled,
        Func<bool>? isGameActive = null,
        Action<string>? log = null)
    {
        _getState = getState;
        _startUpdate = startUpdate;
        _isEnabled = isEnabled;
        _isGameActive = isGameActive ?? OmniLibraryGameActivity.IsGameActive;
        _log = log ?? (_ => { });
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(StartupDelay, cancellationToken);
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    RunOnce();
                }
                catch (Exception exception)
                {
                    _log($"auto-update check failed: {exception.Message}");
                }

                await Task.Delay(CheckInterval, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>One pass; returns the update it started, if any.</summary>
    internal (string StoreId, string GameId)? RunOnce()
    {
        if (!_isEnabled() || _isGameActive())
        {
            return null;
        }

        var candidate = SelectUpdate(_getState(), _attempted);
        if (candidate is null)
        {
            return null;
        }

        var (storeId, game) = candidate.Value;
        _attempted.Add(AttemptKey(storeId, game));
        var (started, message) = _startUpdate(storeId, game.Id);
        _log(started
            ? $"auto-update started store={storeId} game={game.Id} version={game.Version}"
            : $"auto-update not started store={storeId} game={game.Id}: {message}");
        return started ? (storeId, game.Id) : null;
    }

    /// <summary>
    /// The next game to update: nothing while any transfer or uninstall runs,
    /// else the first installed, idle Epic or GOG game with an update whose
    /// store has automatic updates on and that was not tried at this version.
    /// </summary>
    internal static (string StoreId, UnifySteamGameState Game)? SelectUpdate(
        UnifySteamSnapshot? state,
        IReadOnlySet<string> attempted)
    {
        if (state?.Stores is null)
        {
            return null;
        }

        var anyBusy = state.Stores
            .SelectMany(store => store.Games ?? [])
            .Any(game => UnifySteamDownloadStatusStore.IsBusyOperation(game.Download?.Status));
        if (anyBusy)
        {
            return null;
        }

        foreach (var store in state.Stores)
        {
            if (!store.Enabled ||
                !store.AutoUpdateGames ||
                !UnifySteamLauncher.SupportsInstallOptions(store.Id))
            {
                continue;
            }

            foreach (var game in store.Games ?? [])
            {
                var status = (game.Download?.Status ?? string.Empty).Trim().ToLowerInvariant();
                if (game.Installed &&
                    game.UpdateAvailable &&
                    !game.RequiresExternalLauncher &&
                    !game.IsPreloaded &&
                    IdleStatuses.Contains(status) &&
                    !attempted.Contains(AttemptKey(store.Id, game)))
                {
                    return (store.Id, game);
                }
            }
        }

        return null;
    }

    private static string AttemptKey(string storeId, UnifySteamGameState game)
    {
        return $"{storeId}:{game.Id}:{game.Version}";
    }
}
