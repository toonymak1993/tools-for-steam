using SteamLoader.App.Infrastructure.StoreSync;
using SteamLoader.App.Models;
using Xunit;

namespace SteamLoader.App.Tests;

public sealed class OmniLibraryAutoUpdateServiceTests
{
    private static UnifySteamGameState Game(
        string id,
        bool installed = true,
        bool update = true,
        string status = "idle",
        string version = "1.0") =>
        new(id, id, installed, false, true, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty,
            version, 0, new UnifySteamDownloadState(status, 0, string.Empty, 0, 0, 0, 0, 0, 0, 0))
        {
            UpdateAvailable = update,
        };

    private static UnifySteamStoreState Store(string id, bool autoUpdate, params UnifySteamGameState[] games) =>
        new(id, id, true, true, true, true, true, true, false, string.Empty, string.Empty, 0, 0, false, false, false,
            string.Empty, string.Empty, string.Empty, string.Empty, null, games.Length, 0, games)
        {
            AutoUpdateGames = autoUpdate,
        };

    private static UnifySteamSnapshot Snapshot(params UnifySteamStoreState[] stores) =>
        new(string.Empty, string.Empty, null, stores);

    [Fact]
    public void SelectUpdate_PicksTheFirstIdleInstalledGameWithAnUpdate()
    {
        var state = Snapshot(
            Store("epic-games", true, Game("NotInstalled", installed: false), Game("Current", update: false), Game("Fortnite")),
            Store("gog-galaxy", true, Game("1207658924")));

        var selected = OmniLibraryAutoUpdateService.SelectUpdate(state, new HashSet<string>());

        Assert.Equal("epic-games", selected?.StoreId);
        Assert.Equal("Fortnite", selected?.Game.Id);
    }

    [Fact]
    public void SelectUpdate_WaitsWhileAnyTransferRuns()
    {
        var state = Snapshot(
            Store("epic-games", true, Game("Fortnite")),
            Store("xbox-game-pass", false, Game("Halo", update: false, status: "downloading")));

        Assert.Null(OmniLibraryAutoUpdateService.SelectUpdate(state, new HashSet<string>()));
    }

    [Fact]
    public void SelectUpdate_HonoursTheStoreSwitchFailuresAndOtherStores()
    {
        var state = Snapshot(
            Store("epic-games", false, Game("Fortnite")),
            Store("gog-galaxy", true, Game("Failed", status: "failed"), Game("Tried", version: "2.0")),
            Store("xbox-game-pass", true, Game("Halo")));

        var attempted = new HashSet<string> { "gog-galaxy:Tried:2.0" };

        Assert.Null(OmniLibraryAutoUpdateService.SelectUpdate(state, attempted));
    }

    [Fact]
    public void RunOnce_StartsOneUpdateAndDoesNotRetryTheSameVersion()
    {
        var state = Snapshot(Store("gog-galaxy", true, Game("1207658924")));
        var started = new List<string>();
        var service = new OmniLibraryAutoUpdateService(
            () => state,
            (storeId, gameId) =>
            {
                started.Add($"{storeId}:{gameId}");
                return (false, "worker failed");
            },
            () => true,
            () => false);

        Assert.Null(service.RunOnce());
        Assert.Null(service.RunOnce());
        Assert.Equal(["gog-galaxy:1207658924"], started);
    }

    [Fact]
    public void RunOnce_DoesNothingWhileAGameRunsOrOmniLibraryIsOff()
    {
        var state = Snapshot(Store("epic-games", true, Game("Fortnite")));
        var calls = 0;
        var gameRunning = new OmniLibraryAutoUpdateService(() => state, (_, _) => { calls++; return (true, ""); }, () => true, () => true);
        var disabled = new OmniLibraryAutoUpdateService(() => state, (_, _) => { calls++; return (true, ""); }, () => false, () => false);

        Assert.Null(gameRunning.RunOnce());
        Assert.Null(disabled.RunOnce());
        Assert.Equal(0, calls);
    }
}
