using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SteamLoader.App.Infrastructure.StoreSync;

/// <summary>
/// GOG cloud saves for OmniLibrary's own GOG launches, like GOG Galaxy and
/// Heroic: before the game starts and after it exits, every cloud storage
/// location the game declares in GOG's remote config is synced with
/// heroic-gogdl's <c>save-sync</c>. gogdl only moves files one way when just
/// one side changed since the last sync; when both changed it leaves both
/// untouched, so saves are never overwritten silently. Launches delegated to
/// GOG Galaxy are left to Galaxy's own sync.
/// </summary>
internal static class GogCloudSaveSync
{
    internal const string DefaultLocationName = "__default";
    private const string RemoteConfigUrl =
        "https://remote-config.gog.com/components/galaxy_client/clients/{0}?component_version=2.0.45";
    private static readonly TimeSpan RemoteConfigLifetime = TimeSpan.FromDays(3);
    private static readonly TimeSpan SyncTimeout = TimeSpan.FromMinutes(2);
    private static readonly HttpClient HttpClient = new() { Timeout = TimeSpan.FromSeconds(15) };
    private static readonly Regex PlaceholderPattern = new(@"<\?([A-Z_]+)\?>", RegexOptions.CultureInvariant);
    private static readonly Regex SafeId = new(@"^[A-Za-z0-9]{1,64}$", RegexOptions.CultureInvariant);

    internal sealed record SaveLocation(string Name, string Template);

    internal sealed record SyncOutcome(string Name, int ExitCode, bool Conflict, double? Timestamp, string Detail);

    internal static string StateDirectory =>
        Path.Combine(ManagedGogDlHelper.ConfigDirectory, "saves");

    /// <summary>Syncs all cloud save locations of an installed GOG game; never throws.</summary>
    internal static void TrySync(
        string gogdl,
        string authPath,
        string installRoot,
        string gameId,
        string phase,
        Action<string> log)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(gogdl) ||
                string.IsNullOrWhiteSpace(authPath) ||
                string.IsNullOrWhiteSpace(installRoot) ||
                !SafeId.IsMatch(gameId))
            {
                return;
            }

            var clientId = ReadClientId(installRoot, gameId);
            if (string.IsNullOrWhiteSpace(clientId) || !SafeId.IsMatch(clientId))
            {
                log($"cloud saves {phase}: no GOG client id in goggame-{gameId}.info, skipped");
                return;
            }

            var state = LoadState(gameId);
            var locations = GetLocations(clientId, state, log);
            if (locations is null)
            {
                log($"cloud saves {phase}: the game has no GOG cloud storage");
                return;
            }

            var folders = GetWindowsFolders(installRoot);
            var timestamps = state["timestamps"] as JsonObject ?? new JsonObject();
            state["timestamps"] = timestamps;
            foreach (var location in locations)
            {
                var path = ResolveLocation(location.Template, folders);
                if (string.IsNullOrWhiteSpace(path))
                {
                    log($"cloud saves {phase}: location {location.Name} uses an unknown folder ({location.Template}), skipped");
                    continue;
                }

                var lastSync = timestamps[location.Name]?.GetValue<double>() ?? 0;
                var outcome = RunSaveSync(gogdl, authPath, gameId, location.Name, path, lastSync);
                if (outcome.Timestamp is { } timestamp && !outcome.Conflict && outcome.ExitCode == 0)
                {
                    timestamps[location.Name] = timestamp;
                }

                log(outcome.Conflict
                    ? $"cloud saves {phase}: location {location.Name} changed locally and in the cloud since the last sync; both left untouched"
                    : $"cloud saves {phase}: location {location.Name} exit={outcome.ExitCode} {outcome.Detail}");
            }

            SaveState(gameId, state);
        }
        catch (Exception exception)
        {
            // Saves must never keep a game from starting.
            log($"cloud saves {phase} skipped: {exception.Message}");
        }
    }

    internal static string ReadClientId(string installRoot, string gameId)
    {
        var infoPath = Path.Combine(installRoot, $"goggame-{gameId}.info");
        if (!File.Exists(infoPath))
        {
            return string.Empty;
        }

        using var document = JsonDocument.Parse(File.ReadAllText(infoPath));
        return document.RootElement.TryGetProperty("clientId", out var clientId) &&
               clientId.ValueKind == JsonValueKind.String
            ? clientId.GetString() ?? string.Empty
            : string.Empty;
    }

    /// <summary>
    /// Locations from GOG's remote config: null when cloud storage is off,
    /// GOG Galaxy's default folder when it is on without explicit locations.
    /// </summary>
    internal static IReadOnlyList<SaveLocation>? ParseLocations(JsonNode? remoteConfig, string clientId)
    {
        var cloudStorage = remoteConfig?["content"]?["Windows"]?["cloudStorage"];
        if (cloudStorage is null || cloudStorage["enabled"]?.GetValue<bool>() != true)
        {
            return null;
        }

        var locations = new List<SaveLocation>();
        if (cloudStorage["locations"] is JsonArray array)
        {
            foreach (var item in array)
            {
                var name = item?["name"]?.GetValue<string>();
                var template = item?["location"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(template))
                {
                    locations.Add(new SaveLocation(name.Trim(), template.Trim()));
                }
            }
        }

        if (locations.Count == 0)
        {
            locations.Add(new SaveLocation(
                DefaultLocationName,
                $"<?APPLICATION_DATA_LOCAL?>/GOG.com/Galaxy/Applications/{clientId}/Storage/Shared/Files"));
        }

        return locations;
    }

    /// <summary>Replaces GOG's folder placeholders; empty when one is unknown.</summary>
    internal static string ResolveLocation(string template, IReadOnlyDictionary<string, string> folders)
    {
        var unknown = false;
        var resolved = PlaceholderPattern.Replace(template, match =>
        {
            if (folders.TryGetValue(match.Groups[1].Value, out var folder) && !string.IsNullOrWhiteSpace(folder))
            {
                return folder.TrimEnd('\\', '/');
            }

            unknown = true;
            return string.Empty;
        });
        if (unknown || !Path.IsPathFullyQualified(resolved.Replace('/', '\\')))
        {
            return string.Empty;
        }

        return Path.GetFullPath(resolved.Replace('/', '\\'));
    }

    /// <summary>gogdl prints the new sync timestamp as its last stdout line.</summary>
    internal static double? ParseTimestamp(string stdout)
    {
        var lastLine = stdout
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault();
        return double.TryParse(lastLine, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) &&
               value > 0
            ? value
            : null;
    }

    internal static bool IsConflict(string output)
    {
        return output.Contains("conflict", StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<SaveLocation>? GetLocations(string clientId, JsonObject state, Action<string> log)
    {
        JsonNode? remoteConfig = null;
        var cachedAt = state["remoteConfigFetchedUtc"]?.GetValue<string>();
        if (state["remoteConfig"] is JsonNode cached &&
            DateTimeOffset.TryParse(cachedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var fetched) &&
            DateTimeOffset.UtcNow - fetched < RemoteConfigLifetime &&
            state["clientId"]?.GetValue<string>() == clientId)
        {
            remoteConfig = cached;
        }

        if (remoteConfig is null)
        {
            try
            {
                var json = HttpClient
                    .GetStringAsync(string.Format(CultureInfo.InvariantCulture, RemoteConfigUrl, clientId))
                    .GetAwaiter()
                    .GetResult();
                remoteConfig = JsonNode.Parse(json);
                state["remoteConfig"] = remoteConfig?.DeepClone();
                state["remoteConfigFetchedUtc"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
                state["clientId"] = clientId;
            }
            catch (Exception exception)
            {
                // Offline: the last known locations still work for the local side.
                log($"cloud saves: GOG remote config unavailable ({exception.Message})");
                remoteConfig = state["remoteConfig"];
            }
        }

        return ParseLocations(remoteConfig, clientId);
    }

    private static SyncOutcome RunSaveSync(
        string gogdl,
        string authPath,
        string gameId,
        string name,
        string path,
        double lastSync)
    {
        Directory.CreateDirectory(path);
        var startInfo = new ProcessStartInfo
        {
            FileName = gogdl,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in new[]
                 {
                     "--auth-config-path", authPath,
                     "save-sync", path, gameId,
                     "--os", "windows",
                     "--ts", lastSync.ToString("R", CultureInfo.InvariantCulture),
                     "--name", name,
                 })
        {
            startInfo.ArgumentList.Add(argument);
        }

        ManagedGogDlHelper.ConfigureEnvironment(startInfo);
        using var process = Process.Start(startInfo);
        if (process is null)
        {
            return new SyncOutcome(name, -1, false, null, "gogdl did not start");
        }

        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(SyncTimeout))
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch
            {
            }

            return new SyncOutcome(name, -1, false, null, "timed out");
        }

        process.WaitForExit();
        var output = stdout.GetAwaiter().GetResult();
        var errors = stderr.GetAwaiter().GetResult();
        var detail = errors
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault() ?? string.Empty;
        return new SyncOutcome(
            name,
            process.ExitCode,
            IsConflict(errors) || IsConflict(output),
            ParseTimestamp(output),
            detail.Length > 200 ? detail[..200] : detail);
    }

    private static Dictionary<string, string> GetWindowsFolders(string installRoot)
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["INSTALL"] = installRoot,
            ["DOCUMENTS"] = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            ["APPLICATION_DATA_ROAMING"] = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            ["APPLICATION_DATA_LOCAL"] = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            ["APPLICATION_DATA_LOCAL_LOW"] =
                GetKnownFolder(LocalAppDataLowFolder) ?? Path.Combine(profile, "AppData", "LocalLow"),
            ["SAVED_GAMES"] = GetKnownFolder(SavedGamesFolder) ?? Path.Combine(profile, "Saved Games"),
        };
    }

    private static JsonObject LoadState(string gameId)
    {
        try
        {
            var path = Path.Combine(StateDirectory, $"{gameId}.json");
            return File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject state
                ? state
                : new JsonObject();
        }
        catch
        {
            return new JsonObject();
        }
    }

    private static void SaveState(string gameId, JsonObject state)
    {
        Directory.CreateDirectory(StateDirectory);
        var path = Path.Combine(StateDirectory, $"{gameId}.json");
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, state.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temporary, path, overwrite: true);
    }

    private static readonly Guid SavedGamesFolder = new("4C5C32FF-BB9D-43b0-B5B4-2D72E54EAAA4");
    private static readonly Guid LocalAppDataLowFolder = new("A520A1A4-1780-4FF6-BD18-167343C5AF16");

    private static string? GetKnownFolder(Guid folderId)
    {
        try
        {
            if (SHGetKnownFolderPath(folderId, 0, IntPtr.Zero, out var pointer) != 0)
            {
                return null;
            }

            try
            {
                return Marshal.PtrToStringUni(pointer);
            }
            finally
            {
                Marshal.FreeCoTaskMem(pointer);
            }
        }
        catch
        {
            return null;
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetKnownFolderPath(
        [MarshalAs(UnmanagedType.LPStruct)] Guid rfid,
        uint dwFlags,
        IntPtr hToken,
        out IntPtr ppszPath);
}
