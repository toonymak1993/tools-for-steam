using System.Diagnostics;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using WpfApplication = System.Windows.Application;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfColor = System.Windows.Media.Color;

namespace SteamLoader.App.Infrastructure.StoreSync;

/// <summary>
/// Shared isolated WebView sign-in host for OmniLibrary stores. Store-specific
/// endpoints and token handlers live in a small profile; window lifecycle,
/// redirect validation, controller escape behavior and browser isolation are
/// identical for every managed web sign-in.
/// </summary>
internal static class OmniLibraryLoginRuntime
{
    internal const string LoginArgumentPrefix = "--omnilibrary-store-login=";

    public static bool TryParseArguments(IReadOnlyList<string> arguments, out string storeId)
    {
        var argument = arguments.FirstOrDefault(value =>
            value.StartsWith(LoginArgumentPrefix, StringComparison.OrdinalIgnoreCase));
        storeId = argument is null
            ? string.Empty
            : argument[LoginArgumentPrefix.Length..].Trim().ToLowerInvariant();
        return TryGetProfile(storeId, out _);
    }

    public static int Run(string storeId)
    {
        var profile = GetRequiredProfile(storeId);
        var application = new WpfApplication
        {
            ShutdownMode = ShutdownMode.OnMainWindowClose,
        };
        var window = new StoreLoginWindow(profile);
        application.Run(window);
        return window.ResultCode;
    }

    public static Process StartProcess(string storeId)
    {
        var profile = GetRequiredProfile(storeId);
        var executablePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
        {
            throw new InvalidOperationException(
                $"Tools for Steam could not open the {profile.Title} sign-in window.");
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            WorkingDirectory = Path.GetDirectoryName(executablePath) ?? AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = false,
        };
        startInfo.ArgumentList.Add($"{LoginArgumentPrefix}{profile.StoreId}");
        var process = Process.Start(startInfo)
                      ?? throw new InvalidOperationException(
                          $"Tools for Steam could not start the {profile.Title} sign-in window.");
        OmniLibraryLoginWindowFocus.AllowForeground(process);
        return process;
    }

    public static void ClearUserData(string storeId)
    {
        var profile = GetRequiredProfile(storeId);
        if (!Directory.Exists(profile.UserDataFolder))
        {
            return;
        }

        try
        {
            Directory.Delete(profile.UserDataFolder, recursive: true);
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(
                $"{profile.Title} browser data is still in use. Close the sign-in window and try again.",
                exception);
        }
    }

    private static StoreLoginProfile GetRequiredProfile(string storeId) =>
        TryGetProfile(storeId, out var profile)
            ? profile
            : throw new InvalidOperationException("This OmniLibrary store does not support managed web sign-in.");

    private static bool TryGetProfile(string? storeId, out StoreLoginProfile profile)
    {
        var normalizedStoreId = (storeId ?? string.Empty).Trim().ToLowerInvariant();
        if (normalizedStoreId == "xbox-game-pass")
        {
            var authorization = XboxLiveAuthService.CreateAuthorizationRequest();
            profile = new StoreLoginProfile(
                "xbox-game-pass",
                "Xbox",
                authorization.Url,
                "login.microsoftonline.com",
                "/common/oauth2/nativeclient",
                Path.Combine(AppContext.BaseDirectory, "data", "omnilibrary", "xbox-webview2"),
                code =>
                {
                    using var client = new HttpClient
                    {
                        Timeout = TimeSpan.FromSeconds(60),
                    };
                    var session = XboxLiveAuthService.CompleteLoginAsync(
                            code,
                            authorization.CodeVerifier,
                            client,
                            CancellationToken.None)
                        .GetAwaiter()
                        .GetResult();
                    var settings = new StoreSyncSettingsStore(
                        Path.Combine(AppContext.BaseDirectory, "data", "store-sync.json"));
                    XboxLiveAuthService.PersistSession(settings, session);
                    return session.Gamertag;
                },
                authorization.State,
                XboxLiveAuthService.IsTrustedLoginUri);
            return true;
        }
        profile = normalizedStoreId switch
        {
            "epic-games" => new StoreLoginProfile(
                "epic-games",
                "Epic Games",
                UnifySteamService.BuildEpicLoginUrl(),
                "www.epicgames.com",
                "/id/api/redirect",
                Path.Combine(AppContext.BaseDirectory, "data", "omnilibrary", "epic-webview2"),
                ManagedLegendaryHelper.Authenticate),
            "gog-galaxy" => new StoreLoginProfile(
                "gog-galaxy",
                "GOG",
                UnifySteamService.BuildGogLoginUrl(),
                "embed.gog.com",
                "/on_login_success",
                Path.Combine(AppContext.BaseDirectory, "data", "omnilibrary", "gog-webview2"),
                ManagedGogDlHelper.Authenticate),
            _ => null!,
        };
        return profile is not null;
    }

    // Covers a first-time helper download (bounded separately) plus the
    // helper's own two-minute sign-in limit.
    private static readonly TimeSpan AuthenticationTimeout = TimeSpan.FromMinutes(6);

    /// <summary>
    /// Brings an already open sign-in window back in front (a second Sign In
    /// press). The window is an ordinary one the user may leave in the
    /// background; this is the controller-friendly way back to it. The running
    /// sign-in process is asked to come forward itself: it may take the
    /// foreground, the background host may not.
    /// </summary>
    public static void TryActivate(Process process, string storeId)
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(
                    OmniLibraryLoginWindowFocus.ActivationEventName(storeId),
                    out var activation))
            {
                using (activation)
                {
                    activation.Set();
                }

                return;
            }

            process.Refresh();
            var handle = process.MainWindowHandle;
            if (handle != IntPtr.Zero)
            {
                OmniLibraryLoginWindowFocus.TryBringToForeground(handle, keepTopMost: false);
            }
        }
        catch
        {
            // Activation is a convenience; the window remains usable.
        }
    }

    private sealed class StoreLoginWindow : Window
    {
        private static readonly SolidColorBrush WindowBackground = new(WpfColor.FromRgb(12, 16, 22));
        private static readonly SolidColorBrush HeaderBackground = new(WpfColor.FromRgb(20, 25, 33));
        private static readonly SolidColorBrush MutedForeground = new(WpfColor.FromRgb(163, 174, 190));
        private static readonly SolidColorBrush AccentBackground = new(WpfColor.FromRgb(48, 111, 219));

        // Replaced by a fresh one (new state and PKCE verifier) on a retry.
        private StoreLoginProfile _profile;
        private readonly WebView2 _webView = new();
        private readonly TextBlock _statusText = new();
        private readonly System.Windows.Controls.Button _closeButton = new();
        private readonly System.Windows.Controls.Button _steamButton = new();
        private readonly CancellationTokenSource _lifetime = new();
        private IntPtr _handle;
        private bool _openedOverBigPicture;
        private bool _foregroundAtClose;
        private int _loggedHttpErrors;
        private OmniLibraryLoginGamepad? _gamepad;
        private bool _completing;
        private bool _successful;
        private bool _failurePageVisible;
        private bool _failurePageLoading;

        public StoreLoginWindow(StoreLoginProfile profile)
        {
            _profile = profile;
            Title = $"OmniLibrary - {profile.Title} Sign-In";
            Background = WindowBackground;
            Foreground = WpfBrushes.White;
            // An ordinary window, as in ORBIT: title bar, movable, resizable,
            // never top-most. The user can switch to Steam or any other app
            // and come back (taskbar, Alt+Tab, Sign In again). Bounds come
            // from the monitor Big Picture is on (SourceInitialized).
            WindowStyle = WindowStyle.SingleBorderWindow;
            WindowState = WindowState.Normal;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            ResizeMode = ResizeMode.CanResize;
            Width = 1120;
            Height = 860;
            MinWidth = 640;
            MinHeight = 520;
            Topmost = false;
            ShowInTaskbar = true;
            ShowActivated = true;
            Content = BuildContent();
            KeyDown += OnKeyDown;
            SourceInitialized += OnSourceInitialized;
            ContentRendered += (_, _) => ClaimForeground();
            Loaded += OnLoaded;
            Closing += (_, _) => _foregroundAtClose = OmniLibraryLoginWindowFocus.IsForeground(_handle);
            Closed += OnClosed;
            OmniLibraryLoginLog.Write(profile.StoreId, "Sign-in window opened.");
        }

        private void OnSourceInitialized(object? sender, EventArgs e)
        {
            _handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            _openedOverBigPicture = OmniLibraryLoginWindowFocus.FindBigPictureWindow() != IntPtr.Zero;
            OmniLibraryLoginWindowFocus.PlaceOnTargetMonitor(_handle);
            _steamButton.Visibility = _openedOverBigPicture ? Visibility.Visible : Visibility.Collapsed;
            StartActivationListener();
        }

        /// <summary>
        /// Takes the foreground once, retried briefly while Steam settles, when
        /// the window opens or a second Sign In press asks for it. A newly
        /// opened window behind Big Picture would be unreachable with the
        /// controller. After that the window never takes the foreground back:
        /// switching to Steam or another app is the user's choice.
        /// </summary>
        private void ClaimForeground()
        {
            if (_handle == IntPtr.Zero)
            {
                return;
            }

            if (OmniLibraryLoginWindowFocus.TryBringToForeground(_handle, keepTopMost: false))
            {
                FocusPage();
                return;
            }

            var attempt = 0;
            var retry = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(350),
            };
            retry.Tick += (_, _) =>
            {
                attempt++;
                if (_lifetime.IsCancellationRequested ||
                    OmniLibraryLoginWindowFocus.IsForeground(_handle) ||
                    attempt > 8)
                {
                    retry.Stop();
                    return;
                }

                if (OmniLibraryLoginWindowFocus.TryBringToForeground(_handle, keepTopMost: false))
                {
                    FocusPage();
                }
            };
            retry.Start();
        }

        /// <summary>Back to Big Picture; this window stays open behind it.</summary>
        private void SwitchToSteam()
        {
            OmniLibraryLoginGamepad.HideTouchKeyboard();
            if (!OmniLibraryLoginWindowFocus.SwitchToBigPicture())
            {
                WindowState = WindowState.Minimized;
            }
        }

        private void FocusPage()
        {
            try
            {
                Activate();
                _webView.Focus();
            }
            catch
            {
            }
        }

        /// <summary>A second Sign In press signals this event (see TryActivate).</summary>
        private void StartActivationListener()
        {
            EventWaitHandle activation;
            try
            {
                activation = new EventWaitHandle(
                    false,
                    EventResetMode.AutoReset,
                    OmniLibraryLoginWindowFocus.ActivationEventName(_profile.StoreId));
            }
            catch
            {
                return;
            }

            var token = _lifetime.Token;
            var thread = new Thread(() =>
            {
                using (activation)
                {
                    var handles = new WaitHandle[] { activation, token.WaitHandle };
                    while (WaitHandle.WaitAny(handles) == 0)
                    {
                        Dispatcher.BeginInvoke(() =>
                        {
                            if (WindowState == WindowState.Minimized)
                            {
                                WindowState = WindowState.Normal;
                            }

                            ClaimForeground();
                        });
                    }
                }
            })
            {
                IsBackground = true,
                Name = "OmniLibrary sign-in activation",
            };
            thread.Start();
        }

        private void OnClosed(object? sender, EventArgs e)
        {
            _lifetime.Cancel();
            _gamepad?.Dispose();
            OmniLibraryLoginGamepad.HideTouchKeyboard();
            _webView.Dispose();
            OmniLibraryLoginLog.Write(
                _profile.StoreId,
                _successful ? "Sign-in window closed after success." : "Sign-in window closed without sign-in.");
            if (_openedOverBigPicture && _foregroundAtClose)
            {
                // Back to Big Picture with the controller driving Steam again,
                // unless the user had already switched somewhere else.
                OmniLibraryLoginWindowFocus.ReleaseForeground();
                OmniLibraryLoginWindowFocus.ReturnToBigPicture();
            }
        }

        private void StartGamepad()
        {
            _gamepad = new OmniLibraryLoginGamepad(
                Dispatcher,
                () => OmniLibraryLoginWindowFocus.IsForeground(_handle),
                action => _ = OnGamepadActionAsync(action));
            _gamepad.Start();
        }

        private async Task OnGamepadActionAsync(string action)
        {
            if (action == "view")
            {
                SwitchToSteam();
                return;
            }

            if (_webView.CoreWebView2 is null)
            {
                if (action == "b" && !_completing)
                {
                    Close();
                }

                return;
            }

            if (action == "x")
            {
                OmniLibraryLoginGamepad.ShowTouchKeyboard(toggle: true);
                return;
            }

            if (action == "b" && OmniLibraryLoginGamepad.HideTouchKeyboard())
            {
                return;
            }

            string result;
            try
            {
                // Give a key Steam Input may have produced for the same press a
                // moment to reach the page, so the page script can skip ours.
                if (!action.StartsWith("scroll:", StringComparison.Ordinal))
                {
                    await Task.Delay(60);
                }

                var raw = await _webView.CoreWebView2.ExecuteScriptAsync(
                    $"window.__tfsLoginPad ? window.__tfsLoginPad.run({JsonSerializer.Serialize(action)}) : 'missing'");
                result = JsonSerializer.Deserialize<string>(raw) ?? string.Empty;
            }
            catch
            {
                return;
            }

            switch (result)
            {
                case "text":
                    _webView.Focus();
                    OmniLibraryLoginGamepad.ShowTouchKeyboard();
                    break;
                case "back":
                    if (_failurePageVisible)
                    {
                        // Never back into the finished sign-in page.
                        Close();
                    }
                    else if (_webView.CoreWebView2.CanGoBack)
                    {
                        _webView.CoreWebView2.GoBack();
                    }
                    else if (!_completing)
                    {
                        Close();
                    }

                    break;
            }
        }

        public int ResultCode => _successful ? 0 : 1;

        private UIElement BuildContent()
        {
            var root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            var header = new Grid
            {
                Background = HeaderBackground,
                Margin = new Thickness(0),
            };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var textStack = new StackPanel
            {
                Margin = new Thickness(20, 10, 12, 10),
                VerticalAlignment = VerticalAlignment.Center,
            };
            textStack.Children.Add(new TextBlock
            {
                Text = $"{_profile.Title} Sign-In",
                FontSize = 20,
                FontWeight = FontWeights.SemiBold,
                Foreground = WpfBrushes.White,
            });
            _statusText.Text =
                $"Sign in on {_profile.Title}'s secure page. OmniLibrary never reads or stores your password.";
            _statusText.FontSize = 13;
            _statusText.Foreground = MutedForeground;
            _statusText.Margin = new Thickness(0, 4, 0, 0);
            _statusText.TextWrapping = TextWrapping.Wrap;
            textStack.Children.Add(_statusText);
            textStack.Children.Add(new TextBlock
            {
                Text = "Controller: D-pad move · A select · B back · X keyboard · Start confirm · LB/RB next field · View back to Steam",
                FontSize = 12,
                Foreground = MutedForeground,
                Margin = new Thickness(0, 3, 0, 0),
                TextWrapping = TextWrapping.Wrap,
            });
            header.Children.Add(textStack);

            _steamButton.Content = "Back to Steam";
            _steamButton.FontSize = 15;
            _steamButton.FontWeight = FontWeights.SemiBold;
            _steamButton.Foreground = WpfBrushes.White;
            _steamButton.Background = new SolidColorBrush(WpfColor.FromRgb(44, 52, 66));
            _steamButton.BorderThickness = new Thickness(0);
            _steamButton.Padding = new Thickness(18, 9, 18, 9);
            _steamButton.Margin = new Thickness(8, 12, 4, 12);
            _steamButton.VerticalAlignment = VerticalAlignment.Center;
            _steamButton.ToolTip = "Keep this window open in the background and return to Big Picture.";
            _steamButton.Click += (_, _) => SwitchToSteam();
            Grid.SetColumn(_steamButton, 1);
            header.Children.Add(_steamButton);

            _closeButton.Content = "Cancel";
            _closeButton.FontSize = 15;
            _closeButton.FontWeight = FontWeights.SemiBold;
            _closeButton.Foreground = WpfBrushes.White;
            _closeButton.Background = AccentBackground;
            _closeButton.BorderThickness = new Thickness(0);
            _closeButton.Padding = new Thickness(22, 9, 22, 9);
            _closeButton.Margin = new Thickness(8, 12, 18, 12);
            _closeButton.MinWidth = 104;
            _closeButton.VerticalAlignment = VerticalAlignment.Center;
            _closeButton.Click += (_, _) => Close();
            Grid.SetColumn(_closeButton, 2);
            header.Children.Add(_closeButton);

            Grid.SetRow(header, 0);
            root.Children.Add(header);

            _webView.DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, 12, 16, 22);
            Grid.SetRow(_webView, 1);
            root.Children.Add(_webView);
            return root;
        }

        private async void OnLoaded(object sender, RoutedEventArgs e)
        {
            try
            {
                Directory.CreateDirectory(_profile.UserDataFolder);
                var environment = await CoreWebView2Environment.CreateAsync(
                    browserExecutableFolder: null,
                    userDataFolder: _profile.UserDataFolder);
                await _webView.EnsureCoreWebView2Async(environment);

                var settings = _webView.CoreWebView2.Settings;
                settings.AreDevToolsEnabled = false;
                settings.AreDefaultContextMenusEnabled = false;
                settings.IsStatusBarEnabled = false;
                settings.IsZoomControlEnabled = false;

                _webView.CoreWebView2.NavigationStarting += OnNavigationStarting;
                _webView.CoreWebView2.NavigationCompleted += OnNavigationCompleted;
                _webView.CoreWebView2.WebResourceResponseReceived += OnWebResourceResponseReceived;
                _webView.CoreWebView2.NewWindowRequested += OnNewWindowRequested;
                _webView.CoreWebView2.WebMessageReceived += OnWebMessageReceived;
                await _webView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(
                    OmniLibraryLoginGamepad.NavigationScript);
                StartGamepad();
                _webView.CoreWebView2.Navigate(_profile.LoginUrl);
                FocusPage();
            }
            catch (Exception exception)
            {
                ShowFailure(
                    $"The secure {_profile.Title} sign-in window could not be loaded. " +
                    $"Make sure Microsoft Edge WebView2 Runtime is installed. {exception.Message}");
            }
        }

        private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
        {
            if (_failurePageLoading && !e.IsUserInitiated &&
                (e.Uri.StartsWith("data:text/html", StringComparison.OrdinalIgnoreCase) ||
                 e.Uri.Equals("about:blank", StringComparison.OrdinalIgnoreCase)))
            {
                _failurePageLoading = false;
                return;
            }

            if (_failurePageVisible)
            {
                // Late navigation of the page whose sign-in already ended.
                e.Cancel = true;
                return;
            }

            if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) ||
                !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                e.Cancel = true;
                return;
            }

            OmniLibraryLoginLog.Write(
                _profile.StoreId,
                $"Navigate {OmniLibraryLoginLog.Describe(uri)}{(e.IsRedirected ? " (redirect)" : string.Empty)}");
            if (IsRedirect(uri))
            {
                if (!string.IsNullOrWhiteSpace(_profile.ExpectedState) &&
                    !XboxLiveAuthService.ReadQueryValue(uri, "state").Equals(
                        _profile.ExpectedState,
                        StringComparison.Ordinal))
                {
                    e.Cancel = true;
                    ShowFailure("Xbox sign-in returned an invalid security state.");
                    return;
                }
                var providerError = XboxLiveAuthService.ReadQueryValue(
                    uri,
                    "error_description");
                if (string.IsNullOrWhiteSpace(providerError))
                {
                    providerError = XboxLiveAuthService.ReadQueryValue(uri, "error");
                }
                if (!string.IsNullOrWhiteSpace(providerError))
                {
                    e.Cancel = true;
                    OmniLibraryLoginLog.Write(_profile.StoreId, $"Provider returned an error: {providerError}");
                    ShowFailure(providerError);
                    return;
                }
                var code = ExtractAuthorizationCode(uri.Query);
                if (!string.IsNullOrWhiteSpace(code))
                {
                    e.Cancel = true;
                    OmniLibraryLoginLog.Write(_profile.StoreId, $"Authorization code captured from the redirect URL ({code.Length} chars).");
                    _ = CompleteSignInAsync(code);
                }
                return;
            }

            if (_profile.IsTrustedNavigation is not null &&
                !_profile.IsTrustedNavigation(uri))
            {
                OmniLibraryLoginLog.Write(_profile.StoreId, $"Blocked untrusted navigation to {uri.Host}.");
                e.Cancel = true;
            }
        }

        private async void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
        {
            if (!e.IsSuccess || e.HttpStatusCode >= 400)
            {
                OmniLibraryLoginLog.Write(
                    _profile.StoreId,
                    $"Page load finished: success={e.IsSuccess}, HTTP {e.HttpStatusCode}, " +
                    $"error={e.WebErrorStatus}, page={OmniLibraryLoginLog.Describe(_webView.Source)}");
            }

            if (_completing || !e.IsSuccess || _webView.Source is not { } source || !IsRedirect(source))
            {
                return;
            }

            try
            {
                var serializedText = await _webView.CoreWebView2.ExecuteScriptAsync(
                    "document.body ? document.body.innerText : ''");
                var text = JsonSerializer.Deserialize<string>(serializedText) ?? string.Empty;
                var code = ExtractAuthorizationCode(text);
                if (!string.IsNullOrWhiteSpace(code))
                {
                    await CompleteSignInAsync(code);
                }
            }
            catch
            {
                // The response hook below handles redirects that do not expose DOM text.
            }
        }

        private async void OnWebResourceResponseReceived(
            object? sender,
            CoreWebView2WebResourceResponseReceivedEventArgs e)
        {
            if (!Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out var uri))
            {
                return;
            }

            // Store pages show failed API calls (HTTP 400 and friends) only
            // as a short on-page message. Record which request failed.
            if (e.Response.StatusCode >= 400 && _loggedHttpErrors < 80)
            {
                _loggedHttpErrors++;
                OmniLibraryLoginLog.Write(
                    _profile.StoreId,
                    $"HTTP {e.Response.StatusCode} {e.Request.Method} {OmniLibraryLoginLog.Describe(uri)}");
            }

            if (_completing || !IsRedirect(uri))
            {
                return;
            }

            try
            {
                using var content = await e.Response.GetContentAsync();
                using var reader = new StreamReader(content);
                var code = ExtractAuthorizationCode(await reader.ReadToEndAsync());
                if (!string.IsNullOrWhiteSpace(code))
                {
                    await Dispatcher.InvokeAsync(() => _ = CompleteSignInAsync(code));
                }
            }
            catch
            {
                // NavigationCompleted remains as the second extraction path.
            }
        }

        private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
        {
            e.Handled = true;
            if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) &&
                uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
                (_profile.IsTrustedNavigation is null ||
                 _profile.IsTrustedNavigation(uri)))
            {
                _webView.CoreWebView2.Navigate(uri.AbsoluteUri);
            }
        }

        private async Task CompleteSignInAsync(string authorizationCode)
        {
            if (_completing)
            {
                return;
            }

            _completing = true;
            _closeButton.IsEnabled = false;
            _statusText.Foreground = MutedForeground;
            _statusText.Text = $"Sign-in confirmed. Connecting {_profile.Title} to OmniLibrary…";
            OmniLibraryLoginLog.Write(_profile.StoreId, "Redeeming the authorization code.");
            try
            {
                // Close and Escape are disabled while the account is being
                // connected. Bound that phase so a stalled helper download or
                // network call can never leave the window without a way out.
                await Task.Run(() => _profile.Authenticate(authorizationCode))
                    .WaitAsync(AuthenticationTimeout);
                OmniLibraryLoginLog.Write(_profile.StoreId, "Account connected.");
                if (!string.IsNullOrWhiteSpace(_profile.ExpectedState))
                {
                    _webView.CoreWebView2.CookieManager.DeleteAllCookies();
                }
                _successful = true;
                _statusText.Text =
                    $"{_profile.Title} is connected. Your library will now sync automatically.";
                await Task.Delay(650);
                Close();
            }
            catch (TimeoutException)
            {
                _completing = false;
                _closeButton.IsEnabled = true;
                ShowFailure(
                    $"Connecting {_profile.Title} took too long. Check the internet connection, close this window and sign in again.");
            }
            catch (Exception exception)
            {
                _completing = false;
                _closeButton.IsEnabled = true;
                ShowFailure(exception.Message);
            }
        }

        private void ShowFailure(string message)
        {
            OmniLibraryLoginLog.Write(_profile.StoreId, $"Sign-in failed: {message}");
            _statusText.Text = $"Sign-in failed: {message}";
            _statusText.Foreground = WpfBrushes.OrangeRed;
            _closeButton.Content = "Close";
            if (_webView.CoreWebView2 is null || _failurePageVisible)
            {
                return;
            }

            // The authorization code is spent. Leaving the provider page up
            // showed a sign-in that seemed to continue (2026-12-01: Microsoft
            // "Setting up your passkey..." under the error) and every press
            // there repeated the same failure.
            _failurePageVisible = true;
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (_lifetime.IsCancellationRequested || !_failurePageVisible)
                {
                    return;
                }

                try
                {
                    _failurePageLoading = true;
                    _webView.CoreWebView2.Stop();
                    _webView.CoreWebView2.NavigateToString(BuildFailurePage(_profile.Title, message));
                }
                catch
                {
                    _failurePageLoading = false;
                }
            });
        }

        internal static string BuildFailurePage(string title, string message) =>
            $$"""
            <!doctype html><html><head><meta charset="utf-8"><style>
            body{margin:0;height:100vh;display:flex;align-items:center;justify-content:center;background:#0c1016;color:#fff;font:18px "Segoe UI",sans-serif}
            main{max-width:640px;padding:32px;text-align:center}
            h1{font-size:26px;margin:0 0 14px}p{color:#a3aebe;line-height:1.5;margin:0 0 26px;overflow-wrap:anywhere}
            button{font:600 18px "Segoe UI",sans-serif;color:#fff;background:#306fdb;border:0;border-radius:6px;padding:14px 28px}
            </style></head><body><main><h1>{{System.Net.WebUtility.HtmlEncode(title)}} could not be connected</h1>
            <p>{{System.Net.WebUtility.HtmlEncode(message)}}</p>
            <button autofocus onclick="chrome.webview.postMessage('retry')">Sign in with another account</button>
            </main></body></html>
            """;

        private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            // Only our own failure page may restart the sign-in.
            if (!_failurePageVisible || _completing ||
                !Uri.TryCreate(e.Source, UriKind.Absolute, out var source) ||
                source.Scheme is not ("about" or "data"))
            {
                return;
            }

            try
            {
                if (e.TryGetWebMessageAsString() == "retry")
                {
                    RestartSignIn();
                }
            }
            catch (ArgumentException)
            {
            }
        }

        /// <summary>Fresh attempt: no remembered account, new state and verifier.</summary>
        private void RestartSignIn()
        {
            OmniLibraryLoginLog.Write(_profile.StoreId, "Starting over with a fresh sign-in.");
            _profile = GetRequiredProfile(_profile.StoreId);
            _failurePageVisible = false;
            _failurePageLoading = false;
            _statusText.Foreground = MutedForeground;
            _statusText.Text =
                $"Sign in on {_profile.Title}'s secure page. OmniLibrary never reads or stores your password.";
            _closeButton.Content = "Cancel";
            _webView.CoreWebView2.CookieManager.DeleteAllCookies();
            _webView.CoreWebView2.Navigate(_profile.LoginUrl);
            FocusPage();
        }

        private void OnKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == Key.Escape && !_completing)
            {
                Close();
            }
        }

        private bool IsRedirect(Uri uri) =>
            uri.Host.Equals(_profile.RedirectHost, StringComparison.OrdinalIgnoreCase) &&
            uri.AbsolutePath.Equals(_profile.RedirectPath, StringComparison.OrdinalIgnoreCase);

        private static string ExtractAuthorizationCode(string value)
        {
            var trimmed = value?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(trimmed))
            {
                return string.Empty;
            }

            if (trimmed.StartsWith('?'))
            {
                foreach (var segment in trimmed[1..].Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    var parts = segment.Split('=', 2);
                    if (parts.Length == 2 &&
                        (parts[0].Equals("authorizationCode", StringComparison.OrdinalIgnoreCase) ||
                         parts[0].Equals("code", StringComparison.OrdinalIgnoreCase)))
                    {
                        return Uri.UnescapeDataString(parts[1]);
                    }
                }
            }

            try
            {
                using var document = JsonDocument.Parse(trimmed);
                if (document.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var propertyName in new[] { "authorizationCode", "code" })
                    {
                        if (document.RootElement.TryGetProperty(propertyName, out var node) &&
                            node.ValueKind == JsonValueKind.String &&
                            !string.IsNullOrWhiteSpace(node.GetString()))
                        {
                            return node.GetString()!.Trim();
                        }
                    }
                }
            }
            catch (JsonException)
            {
            }

            var match = System.Text.RegularExpressions.Regex.Match(
                trimmed,
                @"(?:authorizationCode|code)\s*[=:]\s*[""']?(?<code>[A-Za-z0-9._-]+)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            return match.Success ? match.Groups["code"].Value : string.Empty;
        }
    }

    private sealed record StoreLoginProfile(
        string StoreId,
        string Title,
        string LoginUrl,
        string RedirectHost,
        string RedirectPath,
        string UserDataFolder,
        Func<string, string> Authenticate,
        string ExpectedState = "",
        Func<Uri, bool>? IsTrustedNavigation = null);
}

/// <summary>
/// data\omnilibrary-signin.log: what the sign-in window saw, so a failed
/// sign-in ("HTTP 400") can be traced to the step and request that failed.
/// Only hosts, paths, status codes and error texts are written; never query
/// strings, codes, tokens or page content.
/// </summary>
internal static class OmniLibraryLoginLog
{
    private const long MaximumBytes = 512 * 1024;
    private static readonly object Gate = new();

    internal static string LogPath =>
        Path.Combine(AppContext.BaseDirectory, "data", "omnilibrary-signin.log");

    public static string Describe(Uri? uri) =>
        uri is null ? "(none)" : $"{uri.Host}{uri.AbsolutePath}";

    public static void Write(string storeId, string message)
    {
        try
        {
            lock (Gate)
            {
                var path = LogPath;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var info = new FileInfo(path);
                if (info.Exists && info.Length > MaximumBytes)
                {
                    File.Move(path, path + ".old", overwrite: true);
                }

                File.AppendAllText(
                    path,
                    $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff} [{Environment.ProcessId}] {storeId}: {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // Diagnostics never break sign-in.
        }
    }
}
