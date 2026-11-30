using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;

namespace SteamLoader.App.Infrastructure.StoreSync;

/// <summary>
/// Owns OmniLibrary's pinned Legendary helper and its isolated sign-in state.
/// It never imports Epic Games Launcher credentials, because doing that can sign
/// the official launcher out.
/// </summary>
internal static class ManagedLegendaryHelper
{
    internal const string Version = "0.20.43";
    internal const string DownloadUrl =
        "https://github.com/Heroic-Games-Launcher/legendary/releases/download/0.20.43/legendary_windows_x86_64.exe";
    internal const string Sha256 =
        "ec1ad2d19d44e07b2b0330191c300979f102c509f2a889708099f453c5188f20";

    private static readonly object InstallGate = new();
    internal static readonly SemaphoreSlim CredentialGate = new(1, 1);
    private static readonly HttpClient HttpClient = new()
    {
        Timeout = TimeSpan.FromMinutes(3),
    };
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(4);

    public static string ToolDirectory =>
        Path.Combine(AppContext.BaseDirectory, "data", "omnilibrary", "helpers");

    public static string ToolPath => Path.Combine(ToolDirectory, "legendary.exe");

    public static string ConfigDirectory =>
        Path.Combine(AppContext.BaseDirectory, "data", "omnilibrary", "legendary");

    public static string UserDataPath => Path.Combine(ConfigDirectory, "user.json");

    public static string ResolveExistingToolPath(string? configuredPath)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath) && File.Exists(configuredPath))
        {
            return Path.GetFullPath(configuredPath);
        }

        return File.Exists(ToolPath) ? ToolPath : string.Empty;
    }

    public static string EnsureInstalled()
    {
        lock (InstallGate)
        {
            if (File.Exists(ToolPath) && HasExpectedHash(ToolPath))
            {
                return ToolPath;
            }

            Directory.CreateDirectory(ToolDirectory);
            var temporaryPath = Path.Combine(
                ToolDirectory,
                $"legendary-{Version}-{Guid.NewGuid():N}.tmp");

            try
            {
                // HttpClient.Timeout ends at the response headers. Bound the
                // body as well so a stalled connection cannot hang sign-in or
                // the first catalog preparation forever.
                using var downloadTimeout = new CancellationTokenSource(DownloadTimeout);
                using var response = HttpClient.GetAsync(
                        DownloadUrl,
                        HttpCompletionOption.ResponseHeadersRead,
                        downloadTimeout.Token)
                    .GetAwaiter()
                    .GetResult();
                response.EnsureSuccessStatusCode();

                using (var source = response.Content.ReadAsStream(downloadTimeout.Token))
                using (var destination = new FileStream(
                           temporaryPath,
                           FileMode.CreateNew,
                           FileAccess.Write,
                           FileShare.None))
                {
                    source.CopyToAsync(destination, downloadTimeout.Token)
                        .GetAwaiter()
                        .GetResult();
                    destination.Flush(flushToDisk: true);
                }

                if (!HasExpectedHash(temporaryPath))
                {
                    throw new InvalidOperationException(
                        "The downloaded Epic helper failed its integrity check.");
                }

                File.Move(temporaryPath, ToolPath, overwrite: true);
                return ToolPath;
            }
            catch (OperationCanceledException exception)
            {
                throw new InvalidOperationException(
                    "The Epic helper download did not finish in time. Check the internet connection and try again.",
                    exception);
            }
            finally
            {
                try
                {
                    if (File.Exists(temporaryPath))
                    {
                        File.Delete(temporaryPath);
                    }
                }
                catch
                {
                }
            }
        }
    }

    public static void ConfigureEnvironment(ProcessStartInfo startInfo)
    {
        Directory.CreateDirectory(ConfigDirectory);
        startInfo.Environment["LEGENDARY_CONFIG_PATH"] = ConfigDirectory;
    }

    public static string Authenticate(string authorizationCode)
    {
        if (string.IsNullOrWhiteSpace(authorizationCode))
        {
            throw new InvalidOperationException("Epic did not return an authorization code.");
        }

        CredentialGate.Wait();
        try
        {
            var toolPath = EnsureInstalled();
            var startInfo = new ProcessStartInfo
            {
                FileName = toolPath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            startInfo.ArgumentList.Add("auth");
            startInfo.ArgumentList.Add("--code");
            startInfo.ArgumentList.Add(authorizationCode.Trim());
            ConfigureEnvironment(startInfo);

            using var process = new Process
            {
                StartInfo = startInfo,
            };
            process.Start();
            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();
            process.WaitForExit(120000);
            if (!process.HasExited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                }

                throw new InvalidOperationException("Epic sign-in timed out.");
            }

            Task.WaitAll(outputTask, errorTask);
            if (process.ExitCode != 0 || !File.Exists(UserDataPath))
            {
                throw new InvalidOperationException(
                    SummarizeHelperFailure("Epic", process.ExitCode, errorTask.Result, outputTask.Result));
            }

            return toolPath;
        }
        finally
        {
            CredentialGate.Release();
        }
    }

    public static void ClearAuthentication()
    {
        CredentialGate.Wait();
        try
        {
            var toolPath = ResolveExistingToolPath(null);
            if (!string.IsNullOrWhiteSpace(toolPath))
            {
                try
                {
                    var startInfo = new ProcessStartInfo
                    {
                        FileName = toolPath,
                        UseShellExecute = false,
                        RedirectStandardOutput = false,
                        RedirectStandardError = false,
                        CreateNoWindow = true,
                        WindowStyle = ProcessWindowStyle.Hidden,
                    };
                    startInfo.ArgumentList.Add("auth");
                    startInfo.ArgumentList.Add("--delete");
                    ConfigureEnvironment(startInfo);
                    using var process = Process.Start(startInfo);
                    if (process is not null && !process.WaitForExit(60000))
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                catch
                {
                    // Local credential deletion below is still mandatory even if the
                    // helper cannot revoke the session remotely.
                }
            }

            try
            {
                if (File.Exists(UserDataPath))
                {
                    File.Delete(UserDataPath);
                }
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException(
                    "Epic credentials are still in use. Close the Epic sign-in window and try again.",
                    exception);
            }
        }
        finally
        {
            CredentialGate.Release();
        }
    }

    /// <summary>
    /// The helper's own error line, not its whole INFO log. Legendary and
    /// gogdl print progress to stderr even on success, so the first non-empty
    /// stream used to hide the actual reason behind "[cli] INFO: ..." lines.
    /// </summary>
    internal static string SummarizeHelperFailure(string store, int exitCode, string standardError, string standardOutput)
    {
        var lines = $"{standardError}\n{standardOutput}"
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line.Length > 0)
            .ToArray();
        var interesting = lines.LastOrDefault(line =>
                line.Contains("ERROR", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("errorMessage", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("HTTP", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Exception", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("failed", StringComparison.OrdinalIgnoreCase))
            ?? lines.LastOrDefault();
        if (string.IsNullOrWhiteSpace(interesting) ||
            interesting.Equals("{\"error\": true}", StringComparison.Ordinal))
        {
            return $"{store} rejected the sign-in code (helper exit {exitCode}). Close this window and sign in again.";
        }

        // Strip the logger prefix ("[cli] ERROR: ").
        var marker = interesting.IndexOf("ERROR:", StringComparison.OrdinalIgnoreCase);
        if (marker >= 0)
        {
            interesting = interesting[(marker + "ERROR:".Length)..].Trim();
        }

        if (interesting.Length > 300)
        {
            interesting = interesting[..300] + "…";
        }

        return $"{store} sign-in failed: {interesting}";
    }

    private static bool HasExpectedHash(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var actualHash = Convert.ToHexString(SHA256.HashData(stream));
            return actualHash.Equals(Sha256, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }
}
