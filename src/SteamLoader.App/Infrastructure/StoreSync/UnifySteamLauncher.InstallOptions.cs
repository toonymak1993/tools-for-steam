using System.Globalization;
using System.Text.Json;

namespace SteamLoader.App.Infrastructure.StoreSync;

internal sealed record OmniLibraryInstallLocation(
    string Path,
    string Label,
    long FreeBytes,
    bool IsDefault);

internal sealed record OmniLibraryInstallLanguage(
    string Code,
    string Label,
    long DiskBytes);

internal sealed record OmniLibraryInstallOptions(
    string StoreId,
    string GameId,
    long DownloadBytes,
    long DiskBytes,
    IReadOnlyList<OmniLibraryInstallLocation> Locations,
    string SelectedPath,
    IReadOnlyList<OmniLibraryInstallLanguage> Languages,
    string SelectedLanguage,
    int DlcCount,
    bool IncludeDlc,
    string Warning);

/// <summary>
/// The install page of OmniLibrary's own downloads (Epic and GOG): where the
/// game goes, which language (GOG builds per language) and whether owned DLC
/// comes along. Xbox installs are placed by Windows and need no page.
/// </summary>
internal static partial class UnifySteamLauncher
{
    internal static bool SupportsInstallOptions(string storeId)
    {
        return storeId is "epic-games" or "gog-galaxy";
    }

    internal static OmniLibraryInstallOptions GetInstallOptions(string storeId, string gameId)
    {
        if (!SupportsInstallOptions(storeId) || !IsSafeLauncherId(gameId))
        {
            throw new InvalidOperationException("This game has no install options.");
        }

        var configuration = LoadStoreSyncConfiguration();
        configuration.UnifySteam.Stores.TryGetValue(storeId, out var store);
        var cachedGame = store?.Cache?.Games?.FirstOrDefault(game =>
            game is not null && string.Equals(game.Id, gameId, StringComparison.OrdinalIgnoreCase));
        var previous = OmniLibraryInstallChoices.Get(storeId, gameId);
        var defaultBase = storeId == "epic-games"
            ? GetEpicDefaultBasePath(store?.InstallPath)
            : GetGogPreferredInstallPath();
        var folderName = storeId == "epic-games" ? "Epic" : "GOG";
        var locations = BuildInstallLocations(
            defaultBase,
            folderName,
            previous?.BasePath,
            EnumerateInstallDrives());
        var selectedPath = locations.FirstOrDefault(location =>
                               !string.IsNullOrWhiteSpace(previous?.BasePath) &&
                               string.Equals(location.Path, previous.BasePath, StringComparison.OrdinalIgnoreCase))?.Path
                           ?? locations.First(location => location.IsDefault).Path;

        if (storeId == "epic-games")
        {
            long downloadBytes = 0;
            long diskBytes = 0;
            var warning = string.Empty;
            try
            {
                var legendary = ResolveLegendaryTool(installWhenMissing: true);
                var output = RunHiddenAndCapture(legendary, "info", gameId, "--json");
                using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(output) ? "{}" : output);
                var manifest = document.RootElement.TryGetProperty("manifest", out var node) &&
                               node.ValueKind == JsonValueKind.Object
                    ? node
                    : document.RootElement;
                downloadBytes = ReadJsonInt64(manifest, "download_size");
                diskBytes = ReadJsonInt64(manifest, "disk_size");
            }
            catch (Exception exception)
            {
                warning = $"Epic did not report the download size ({exception.Message}).";
            }

            var dlcCount = cachedGame?.DlcAppNames?.Count ?? 0;
            return new OmniLibraryInstallOptions(
                storeId,
                gameId,
                downloadBytes,
                diskBytes,
                locations,
                selectedPath,
                [],
                string.Empty,
                dlcCount,
                previous?.IncludeDlc ?? true,
                warning);
        }

        var includeDlc = previous?.IncludeDlc ?? store?.IncludeGogDlc ?? true;
        var gogWarning = string.Empty;
        IReadOnlyList<OmniLibraryInstallLanguage> languages = [];
        var gogDlcCount = 0;
        try
        {
            var gogdl = ResolveGogTool(installWhenMissing: true);
            var authPath = FindGogAuthPath();
            var output = RunHiddenAndCapture(
                gogdl,
                "--auth-config-path",
                authPath,
                "info",
                gameId,
                "--platform",
                "windows",
                "--with-dlcs");
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(output) ? "{}" : output);
            languages = ParseGogInstallLanguages(document.RootElement);
            gogDlcCount = document.RootElement.TryGetProperty("dlcs", out var dlcs) &&
                          dlcs.ValueKind == JsonValueKind.Array
                ? dlcs.GetArrayLength()
                : 0;
        }
        catch (Exception exception)
        {
            gogWarning = $"GOG did not report the game's languages and size ({exception.Message}).";
        }

        var selectedLanguage = PickInstallLanguage(
            languages.Select(language => language.Code).ToArray(),
            previous?.Language,
            CultureInfo.CurrentUICulture.Name);
        var selectedDiskBytes = languages
            .FirstOrDefault(language => language.Code == selectedLanguage)?.DiskBytes ?? 0;
        return new OmniLibraryInstallOptions(
            storeId,
            gameId,
            0,
            selectedDiskBytes,
            locations,
            selectedPath,
            languages,
            selectedLanguage,
            gogDlcCount,
            includeDlc,
            gogWarning);
    }

    /// <summary>gogdl info: "size" holds "*" (shared files) and one entry per language.</summary>
    internal static IReadOnlyList<OmniLibraryInstallLanguage> ParseGogInstallLanguages(JsonElement info)
    {
        if (!info.TryGetProperty("size", out var sizes) || sizes.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        long commonBytes = 0;
        var perLanguage = new List<(string Code, long Bytes)>();
        foreach (var size in sizes.EnumerateObject())
        {
            var bytes = size.Value.ValueKind == JsonValueKind.Object
                ? ReadJsonInt64(size.Value, "disk_size")
                : 0;
            if (size.NameEquals("*"))
            {
                commonBytes = bytes;
            }
            else if (!string.IsNullOrWhiteSpace(OmniLibraryInstallChoices.NormalizeLanguage(size.Name)))
            {
                perLanguage.Add((size.Name, bytes));
            }
        }

        return perLanguage
            .Select(entry => new OmniLibraryInstallLanguage(
                entry.Code,
                DescribeLanguage(entry.Code),
                commonBytes + entry.Bytes))
            .OrderBy(language => language.Label, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    /// <summary>The remembered language, else Windows' language, else English, else the first.</summary>
    internal static string PickInstallLanguage(
        IReadOnlyList<string> available,
        string? remembered,
        string windowsLanguage)
    {
        if (available.Count == 0)
        {
            return string.Empty;
        }

        string? Find(string? code) => string.IsNullOrWhiteSpace(code)
            ? null
            : available.FirstOrDefault(value => string.Equals(value, code, StringComparison.OrdinalIgnoreCase));
        string? FindNeutral(string? code)
        {
            var neutral = (code ?? string.Empty).Split('-')[0];
            return string.IsNullOrWhiteSpace(neutral)
                ? null
                : available.FirstOrDefault(value =>
                    string.Equals(value.Split('-')[0], neutral, StringComparison.OrdinalIgnoreCase));
        }

        return Find(remembered)
               ?? Find(windowsLanguage)
               ?? FindNeutral(windowsLanguage)
               ?? Find("en-US")
               ?? FindNeutral("en")
               ?? available[0];
    }

    internal static IReadOnlyList<OmniLibraryInstallLocation> BuildInstallLocations(
        string defaultBase,
        string storeFolderName,
        string? rememberedBase,
        IReadOnlyList<(string Root, string Label, long FreeBytes)> drives)
    {
        var locations = new List<OmniLibraryInstallLocation>();
        void Add(string path, bool isDefault)
        {
            if (string.IsNullOrWhiteSpace(path) ||
                locations.Any(location => string.Equals(location.Path, path, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            var root = System.IO.Path.GetPathRoot(path) ?? string.Empty;
            var drive = drives.FirstOrDefault(entry => string.Equals(entry.Root, root, StringComparison.OrdinalIgnoreCase));
            var driveLabel = string.IsNullOrWhiteSpace(drive.Root)
                ? root.TrimEnd('\\')
                : drive.Label;
            locations.Add(new OmniLibraryInstallLocation(
                path,
                isDefault ? $"{driveLabel} (default) · {path}" : $"{driveLabel} · {path}",
                drive.FreeBytes,
                isDefault));
        }

        Add(System.IO.Path.GetFullPath(defaultBase), true);
        var remembered = OmniLibraryInstallChoices.NormalizeBasePath(rememberedBase);
        if (!string.IsNullOrWhiteSpace(remembered))
        {
            Add(remembered, false);
        }

        var defaultRoot = System.IO.Path.GetPathRoot(System.IO.Path.GetFullPath(defaultBase)) ?? string.Empty;
        foreach (var drive in drives)
        {
            if (string.Equals(drive.Root, defaultRoot, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            Add(System.IO.Path.Combine(drive.Root, "Games", storeFolderName), false);
        }

        return locations;
    }

    private static IReadOnlyList<(string Root, string Label, long FreeBytes)> EnumerateInstallDrives()
    {
        var drives = new List<(string Root, string Label, long FreeBytes)>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady || drive.DriveType is not (DriveType.Fixed or DriveType.Removable))
                {
                    continue;
                }

                var letter = drive.Name.TrimEnd('\\');
                var label = string.IsNullOrWhiteSpace(drive.VolumeLabel)
                    ? letter
                    : $"{drive.VolumeLabel} ({letter})";
                drives.Add((drive.Name, label, drive.AvailableFreeSpace));
            }
            catch
            {
                // A drive that disappears while listing is simply not offered.
            }
        }

        return drives;
    }

    private static string GetEpicDefaultBasePath(string? configuredBasePath)
    {
        return string.IsNullOrWhiteSpace(configuredBasePath)
            ? System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Games")
            : System.IO.Path.GetFullPath(configuredBasePath);
    }

    /// <summary>The base folder of a GOG game: the one picked on its install page, else the store's.</summary>
    private static string GetGogInstallBase(string gameId)
    {
        var chosen = OmniLibraryInstallChoices.NormalizeBasePath(
            OmniLibraryInstallChoices.Get("gog-galaxy", gameId)?.BasePath);
        return string.IsNullOrWhiteSpace(chosen) ? GetGogPreferredInstallPath() : chosen;
    }

    private static string DescribeLanguage(string code)
    {
        try
        {
            var culture = CultureInfo.GetCultureInfo(code);
            return string.IsNullOrWhiteSpace(culture.NativeName) || culture.NativeName == code
                ? code
                : $"{culture.NativeName} ({code})";
        }
        catch (CultureNotFoundException)
        {
            return code;
        }
    }
}
