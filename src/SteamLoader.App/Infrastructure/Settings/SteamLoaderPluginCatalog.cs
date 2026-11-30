namespace SteamLoader.App.Infrastructure.Settings;

public static class SteamLoaderPluginCatalog
{
    public static readonly IReadOnlyList<SteamLoaderPluginDefinition> Definitions =
        BuildDefinitions();

    internal static IReadOnlyList<SteamLoaderPluginDefinition> BuildDefinitions()
    {
        var definitions = new List<SteamLoaderPluginDefinition>
        {
        new("processes", "Processes", "Window switcher for visible app windows.", true),
        new("app-start", "Apps", "One-click launcher for installed Windows apps.", true),
        new("store-sync", "Store Sync", "Launcher sync, Steam shortcuts, artwork updates, and store collections.", true, false),
        new("library-tabs", "Library Tabs", "Your own Library tabs with filters, and Steam's tabs hidden or in your order.", true),
        new("omnilibrary", "OmniLibrary", "Bring Xbox and Epic libraries into dedicated Steam tabs with download, play, and safe uninstall actions.", true, false),
        new("auto-sisr", "Auto SISR", "Starts SISR marker mode for selected non-Steam games.", true, false),
        new("curtain", "TFS Curtain", "Covers launchers and desktop transitions until the game is ready.", true),
        new("trailers", "TFS Trailers", "Plays the game's trailer in the game page header after a few seconds.", true),
        new("popups", "TFS Popups", "Themed popups instead of Steam's notifications, per category, plus a volume indicator in shell mode.", true),
        new("overture", "TFS Overture", "Plays each game's theme music on its game page, from your own files or found on YouTube.", true),
        new("metadata", "Metadata", "Description, developer, release date, rating and news on game pages of non-Steam games.", true),
        new("artwork", "TFS Artworks", "Artwork page for covers, heroes, logos and icons from SteamGridDB and Steam, Perfect Hero and library tools.", true),
        new("audio", "Audio", "Output device switching and system volume controls.", true),
        new("performance", "Performance", "RTSS overlay modes, live metrics, and per-game FPS limiting.", true),
        new("hltb", "HLTB", "HowLongToBeat game page estimates.", true),
        new("discord", "Discord", "See online friends and browse servers with presence counts.", true, false),
        new("themes", "CSSLoader", "Controller for local CSSLoader themes, presets, and backend tools.", true),
        new("egpu", "eGPU", "External graphics over USB4, Thunderbolt or OcuLink: status, screen switch, safe disconnect and a GPU per game.", true),
        new("smart-home", "Homey", "Rooms, lights, moods, colors, and flows from Homey with a provider-neutral foundation.", true, false),
        new("power", "Power", "Recovery and power actions. This stays available for safety.", false),
        };

        return definitions;
    }

    public static SteamLoaderPluginDefinition? Find(string? pluginId)
    {
        if (string.IsNullOrWhiteSpace(pluginId))
        {
            return null;
        }

        return Definitions.FirstOrDefault(plugin =>
            string.Equals(plugin.Id, pluginId, StringComparison.OrdinalIgnoreCase));
    }
}

public sealed record SteamLoaderPluginDefinition(
    string Id,
    string Title,
    string Description,
    bool CanDisable,
    bool DefaultEnabled = true);
