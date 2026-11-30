using Microsoft.Win32;

namespace SteamLoader.App.Infrastructure.Egpu;

/// <summary>
/// Per-app GPU choice of Windows (Settings > System > Display > Graphics):
/// HKCU\Software\Microsoft\DirectX\UserGpuPreferences, value name = exe path,
/// data like "GpuPreference=2;". Other flags in the same string (AutoHDREnable,
/// SwapEffectUpgradeEnable, AppStatus ...) belong to Windows and stay untouched.
/// The choice applies the next time the game starts.
/// </summary>
internal static class GpuPreferenceRegistry
{
    public const string KeyPath = @"Software\Microsoft\DirectX\UserGpuPreferences";
    private const string PreferenceName = "GpuPreference";

    /// <summary>"auto" (Windows decides: games follow the main screen), "igpu" (power saving) or "egpu" (high performance).</summary>
    public static string Read(string executablePath)
    {
        using var key = Registry.CurrentUser.OpenSubKey(KeyPath, writable: false);
        return key?.GetValue(executablePath) is string data ? FromData(data) : "auto";
    }

    public static void Write(string executablePath, string preference)
    {
        using var key = Registry.CurrentUser.CreateSubKey(KeyPath, writable: true)
            ?? throw new InvalidOperationException("The Windows graphics settings could not be opened.");
        var current = key.GetValue(executablePath) as string ?? string.Empty;
        var updated = Merge(current, preference);
        if (updated.Length == 0)
        {
            key.DeleteValue(executablePath, throwOnMissingValue: false);
        }
        else
        {
            key.SetValue(executablePath, updated, RegistryValueKind.String);
        }
    }

    internal static string FromData(string data)
    {
        foreach (var (name, value) in Parse(data))
        {
            if (name.Equals(PreferenceName, StringComparison.OrdinalIgnoreCase))
            {
                return value.Trim() switch
                {
                    "1" => "igpu",
                    "2" => "egpu",
                    _ => "auto",
                };
            }
        }

        return "auto";
    }

    /// <summary>Sets or removes GpuPreference and keeps every other flag in its place.</summary>
    internal static string Merge(string data, string preference)
    {
        var number = preference switch
        {
            "igpu" => "1",
            "egpu" => "2",
            _ => null,
        };

        var parts = Parse(data).ToList();
        var index = parts.FindIndex(part => part.Name.Equals(PreferenceName, StringComparison.OrdinalIgnoreCase));
        if (number is null)
        {
            if (index >= 0)
            {
                parts.RemoveAt(index);
            }
        }
        else if (index >= 0)
        {
            parts[index] = (PreferenceName, number);
        }
        else
        {
            parts.Add((PreferenceName, number));
        }

        return string.Concat(parts.Select(part => $"{part.Name}={part.Value};"));
    }

    private static IEnumerable<(string Name, string Value)> Parse(string data)
    {
        foreach (var segment in (data ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var equals = segment.IndexOf('=');
            if (equals > 0)
            {
                yield return (segment[..equals].Trim(), segment[(equals + 1)..].Trim());
            }
        }
    }
}
