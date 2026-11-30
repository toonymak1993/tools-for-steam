using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SteamLoader.App.Infrastructure.StoreSync;

/// <summary>
/// What the person picked on the install page for one OmniLibrary game:
/// install location (a base folder; the store adds the game folder), game
/// language (GOG) and whether owned DLC comes along. The API process writes
/// it right before it starts the download worker, the worker reads it. It is
/// kept after the install: GOG updates, repairs and uninstalls need the same
/// base folder and language.
/// </summary>
internal sealed record OmniLibraryInstallChoice(
    string BasePath,
    string Language,
    bool? IncludeDlc,
    DateTimeOffset SavedUtc);

internal static class OmniLibraryInstallChoices
{
    private static readonly object Gate = new();
    private static readonly Regex LanguagePattern =
        new(@"^[A-Za-z]{2,3}(?:-[A-Za-z0-9]{2,8}){0,2}$", RegexOptions.CultureInvariant);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    internal static string FilePath { get; set; } =
        Path.Combine(AppContext.BaseDirectory, "data", "omnilibrary", "install-choices.json");

    public static OmniLibraryInstallChoice? Get(string storeId, string gameId)
    {
        lock (Gate)
        {
            return Load().TryGetValue(Key(storeId, gameId), out var choice) ? choice : null;
        }
    }

    public static void Set(string storeId, string gameId, OmniLibraryInstallChoice choice)
    {
        lock (Gate)
        {
            var choices = Load();
            choices[Key(storeId, gameId)] = choice;
            Save(choices);
        }
    }

    /// <summary>
    /// A full local folder on a fixed or removable drive, or empty when the
    /// value cannot be used (relative, UNC, unknown drive, invalid name).
    /// </summary>
    public static string NormalizeBasePath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        try
        {
            var trimmed = value.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(trimmed) || trimmed.StartsWith(@"\\", StringComparison.Ordinal))
            {
                return string.Empty;
            }

            var full = Path.GetFullPath(trimmed)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var root = Path.GetPathRoot(full);
            if (string.IsNullOrWhiteSpace(root) || full.Length <= root.TrimEnd('\\').Length)
            {
                // A bare drive root would make the drive itself the game folder base.
                return string.Empty;
            }

            var drive = new DriveInfo(root);
            return drive.IsReady && drive.DriveType is DriveType.Fixed or DriveType.Removable
                ? full
                : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    public static string NormalizeLanguage(string? value)
    {
        var trimmed = (value ?? string.Empty).Trim();
        return LanguagePattern.IsMatch(trimmed) ? trimmed : string.Empty;
    }

    private static string Key(string storeId, string gameId)
    {
        return $"{storeId.Trim().ToLowerInvariant()}:{gameId.Trim()}";
    }

    private static Dictionary<string, OmniLibraryInstallChoice> Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                return JsonSerializer.Deserialize<Dictionary<string, OmniLibraryInstallChoice>>(
                           File.ReadAllText(FilePath),
                           JsonOptions)
                       ?? new Dictionary<string, OmniLibraryInstallChoice>(StringComparer.OrdinalIgnoreCase);
            }
        }
        catch
        {
            // A damaged file only loses the remembered choices.
        }

        return new Dictionary<string, OmniLibraryInstallChoice>(StringComparer.OrdinalIgnoreCase);
    }

    private static void Save(Dictionary<string, OmniLibraryInstallChoice> choices)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var temporary = $"{FilePath}.{Environment.ProcessId.ToString(CultureInfo.InvariantCulture)}.tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(choices, JsonOptions));
        File.Move(temporary, FilePath, overwrite: true);
    }
}
