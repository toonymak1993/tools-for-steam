namespace SteamLoader.App.Services;

/// <summary>
/// Manual startup mode has no tray icon to quit from, so Tools for Steam ends
/// together with Steam. Steam has to be gone for a while first: TFS itself
/// restarts Steam now and then, and Steam restarts itself for updates.
/// </summary>
internal sealed class ManualModeSteamExitTracker
{
    /// <summary>Steam was running and has been gone this long.</summary>
    public static readonly TimeSpan SteamGoneGrace = TimeSpan.FromSeconds(45);

    /// <summary>Steam never came up after TFS was started by hand.</summary>
    public static readonly TimeSpan SteamNeverStartedGrace = TimeSpan.FromMinutes(3);

    private DateTime _armedAt;
    private DateTime? _steamGoneSince;
    private bool _steamSeen;

    public ManualModeSteamExitTracker(DateTime now)
    {
        Reset(now);
    }

    /// <summary>Starts over, for example when Manual mode was just chosen.</summary>
    public void Reset(DateTime now)
    {
        _armedAt = now;
        _steamGoneSince = null;
        _steamSeen = false;
    }

    public bool ShouldExit(bool steamRunning, DateTime now)
    {
        if (steamRunning)
        {
            _steamSeen = true;
            _steamGoneSince = null;
            return false;
        }

        if (!_steamSeen)
        {
            return now - _armedAt >= SteamNeverStartedGrace;
        }

        _steamGoneSince ??= now;
        return now - _steamGoneSince.Value >= SteamGoneGrace;
    }
}
