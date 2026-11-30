// Launcher inside the Tools for Steam Gaming Home package (Xbox full screen
// experience home app). Compiled by scripts/build-gaming-home-package.ps1 with
// the .NET Framework compiler that ships with Windows, so it stays a few KB
// and needs no runtime of its own. Keep it C# 5 (no string interpolation,
// no ?. operator).
//
// Windows starts this exe when the Xbox full screen experience opens its home
// app (at sign-in or with the home button). It starts the installed
// ToolsForSteam.exe with --xbox-mode: TFS shows its splash and opens Steam Big
// Picture, or, when it already runs, brings Big Picture back to the front.
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32;

internal static class ToolsForSteamGamingHome
{
    private const string StateKeyPath = @"Software\GCM\SteamTools";
    // Written by TFS when the user turns the integration on (also covers dev
    // builds); the installer's InstallPath is the fallback.
    private const string ExecutableValueName = "GamingHomeExecutable";
    private const string InstallPathValueName = "InstallPath";
    private const string MainExecutableName = "ToolsForSteam.exe";
    private const string XboxModeArgument = "--xbox-mode";

    [STAThread]
    private static int Main()
    {
        bool firstInstance;
        using (var instanceMutex = new Mutex(true, @"Local\ToolsForSteam.GamingHome", out firstInstance))
        {
            var executable = ResolveExecutable();
            if (executable == null)
            {
                Log("ToolsForSteam.exe was not found; nothing was started.");
                return 2;
            }

            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = executable,
                    Arguments = XboxModeArgument,
                    WorkingDirectory = Path.GetDirectoryName(executable),
                    UseShellExecute = true
                };
                using (var process = Process.Start(startInfo))
                {
                    Log("Started " + executable + " " + XboxModeArgument +
                        " pid=" + (process == null ? "<none>" : process.Id.ToString()) +
                        " firstInstance=" + firstInstance);
                }
            }
            catch (Exception exception)
            {
                Log("Starting Tools for Steam failed: " + exception.GetType().Name + ": " + exception.Message);
                return 1;
            }

            if (firstInstance)
            {
                // The home app stays alive for the session, so Windows does not
                // treat the full screen experience as having lost its home app.
                WaitWhileFullScreenExperienceRuns();
            }

            GC.KeepAlive(instanceMutex);
            return 0;
        }
    }

    private static string ResolveExecutable()
    {
        try
        {
            using (var key = Registry.CurrentUser.OpenSubKey(StateKeyPath, false))
            {
                if (key != null)
                {
                    var configured = NormalizeExecutable(key.GetValue(ExecutableValueName) as string);
                    if (configured != null)
                    {
                        return configured;
                    }

                    var installPath = key.GetValue(InstallPathValueName) as string;
                    if (!String.IsNullOrWhiteSpace(installPath))
                    {
                        var installed = NormalizeExecutable(Path.Combine(installPath.Trim().Trim('"'), MainExecutableName));
                        if (installed != null)
                        {
                            return installed;
                        }
                    }
                }
            }
        }
        catch (Exception exception)
        {
            Log("Reading the Tools for Steam location failed: " + exception.Message);
        }

        return NormalizeExecutable(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs",
            "ToolsForSteam",
            MainExecutableName));
    }

    private static string NormalizeExecutable(string path)
    {
        if (String.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            var fullPath = Path.GetFullPath(path.Trim().Trim('"'));
            // Only ever start Tools for Steam itself.
            if (!String.Equals(Path.GetFileName(fullPath), MainExecutableName, StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(fullPath))
            {
                return null;
            }

            return fullPath;
        }
        catch
        {
            return null;
        }
    }

    private static void WaitWhileFullScreenExperienceRuns()
    {
        try
        {
            // Give Windows a moment: at sign-in the session may report active
            // only after its home app started.
            var graceUntil = DateTime.UtcNow.AddSeconds(20);
            while (IsGamingFullScreenExperienceActive() || DateTime.UtcNow < graceUntil)
            {
                Thread.Sleep(2000);
            }

            Log("The Xbox full screen experience ended.");
        }
        catch (DllNotFoundException)
        {
        }
        catch (EntryPointNotFoundException)
        {
        }
    }

    private static void Log(string message)
    {
        try
        {
            // Inside the package Windows redirects AppData writes, so this file
            // ends up in the package's own temp folder. TFS logs its side in
            // its own data folder (startup diagnostics).
            var path = Path.Combine(Path.GetTempPath(), "ToolsForSteam-GamingHome.log");
            var info = new FileInfo(path);
            if (info.Exists && info.Length > 256 * 1024)
            {
                info.Delete();
            }

            File.AppendAllText(
                path,
                DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz") + " " + message + Environment.NewLine);
        }
        catch
        {
        }
    }

    [DllImport("api-ms-win-gaming-experience-l1-1-0.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsGamingFullScreenExperienceActive();
}
