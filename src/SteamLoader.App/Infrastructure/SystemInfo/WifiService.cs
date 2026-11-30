using Windows.Devices.Radios;
using Windows.Devices.WiFi;
using Windows.Networking.Connectivity;
using Windows.Security.Credentials;

namespace SteamLoader.App.Infrastructure.SystemInfo;

/// <summary>
/// Wi-Fi for the Quick Settings tab: radio on/off, the connected network, a scan list and
/// connecting to a network (saved and open networks directly, new secured ones with a password).
/// </summary>
public sealed class WifiService
{
    private static readonly TimeSpan NetworkListLifetime = TimeSpan.FromMinutes(2);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _state = new();
    private readonly Action<string> _log;
    private WiFiAdapter? _adapter;
    private bool _accessDenied;
    private bool _scanning;
    private string _connectingSsid = string.Empty;
    private string _message = string.Empty;
    private IReadOnlyList<WiFiAvailableNetwork> _networks = [];
    private DateTimeOffset _networksAt;

    public WifiService(Action<string> log)
    {
        _log = log;
    }

    public async Task<WifiSnapshot> GetStateAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await CreateSnapshotAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<WifiSnapshot> SetEnabledAsync(bool enabled, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var radio = await FindRadioAsync();
            if (radio is null)
            {
                throw new InvalidOperationException("No Wi-Fi adapter was found.");
            }

            if (await Radio.RequestAccessAsync() != RadioAccessStatus.Allowed)
            {
                throw new InvalidOperationException("Windows does not allow Tools for Steam to switch Wi-Fi.");
            }

            var result = await radio.SetStateAsync(enabled ? RadioState.On : RadioState.Off);
            _log($"wifi-radio enabled={enabled} result={result}");
            if (result != RadioAccessStatus.Allowed)
            {
                throw new InvalidOperationException($"Windows refused to switch Wi-Fi ({result}).");
            }

            lock (_state)
            {
                _message = string.Empty;
                if (!enabled)
                {
                    _networks = [];
                }
            }

            return await CreateSnapshotAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Starts a scan in the background; the snapshot reports <c>Scanning</c> until it ends.</summary>
    public async Task<WifiSnapshot> StartScanAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var adapter = await GetAdapterAsync();
            lock (_state)
            {
                if (adapter is not null && !_scanning)
                {
                    _scanning = true;
                    _message = string.Empty;
                    _ = ScanAsync(adapter);
                }
            }

            return await CreateSnapshotAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task ScanAsync(WiFiAdapter adapter)
    {
        try
        {
            await adapter.ScanAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));
            var networks = adapter.NetworkReport.AvailableNetworks.ToArray();
            lock (_state)
            {
                _networks = networks;
                _networksAt = DateTimeOffset.UtcNow;
            }
        }
        catch (Exception exception)
        {
            _log($"wifi-scan-failed type={exception.GetType().Name} message={exception.Message}");
        }
        finally
        {
            lock (_state)
            {
                _scanning = false;
            }
        }
    }

    public async Task<WifiSnapshot> ConnectAsync(string ssid, string? password, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(ssid))
        {
            throw new ArgumentException("No network was selected.");
        }

        WiFiAdapter adapter;
        WiFiAvailableNetwork network;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            adapter = await GetAdapterAsync() ?? throw new InvalidOperationException("No Wi-Fi adapter was found.");
            lock (_state)
            {
                network = _networks
                    .Where(entry => string.Equals(entry.Ssid, ssid, StringComparison.Ordinal))
                    .OrderByDescending(entry => entry.NetworkRssiInDecibelMilliwatts)
                    .FirstOrDefault()
                    ?? throw new InvalidOperationException("This network is no longer in range. Search again.");
                _connectingSsid = ssid;
                _message = string.Empty;
            }
        }
        finally
        {
            _gate.Release();
        }

        try
        {
            var result = string.IsNullOrEmpty(password)
                ? await adapter.ConnectAsync(network, WiFiReconnectionKind.Automatic)
                : await adapter.ConnectAsync(network, WiFiReconnectionKind.Automatic, new PasswordCredential { Password = password });
            _log($"wifi-connect status={result.ConnectionStatus} withPassword={!string.IsNullOrEmpty(password)}");
            lock (_state)
            {
                _message = result.ConnectionStatus switch
                {
                    WiFiConnectionStatus.Success => string.Empty,
                    WiFiConnectionStatus.InvalidCredential => "wrong-password",
                    WiFiConnectionStatus.NetworkNotAvailable => "not-available",
                    WiFiConnectionStatus.Timeout => "timeout",
                    WiFiConnectionStatus.UnsupportedAuthenticationProtocol => "unsupported",
                    WiFiConnectionStatus.AccessRevoked => "access-denied",
                    _ => "failed"
                };
            }
        }
        finally
        {
            lock (_state)
            {
                _connectingSsid = string.Empty;
            }
        }

        return await GetStateAsync(cancellationToken);
    }

    public async Task<WifiSnapshot> DisconnectAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var adapter = await GetAdapterAsync();
            adapter?.Disconnect();
            _log("wifi-disconnect");
            return await CreateSnapshotAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<WiFiAdapter?> GetAdapterAsync()
    {
        if (_adapter is not null)
        {
            return _adapter;
        }

        if (await WiFiAdapter.RequestAccessAsync() != WiFiAccessStatus.Allowed)
        {
            _accessDenied = true;
            return null;
        }

        _accessDenied = false;
        var adapters = await WiFiAdapter.FindAllAdaptersAsync();
        _adapter = adapters.FirstOrDefault();
        return _adapter;
    }

    private static async Task<Radio?> FindRadioAsync()
    {
        try
        {
            var radios = await Radio.GetRadiosAsync();
            return radios.FirstOrDefault(radio => radio.Kind == RadioKind.WiFi);
        }
        catch
        {
            return null;
        }
    }

    private async Task<WifiSnapshot> CreateSnapshotAsync()
    {
        var radio = await FindRadioAsync();
        WiFiAdapter? adapter = null;
        try
        {
            adapter = await GetAdapterAsync();
        }
        catch (Exception exception)
        {
            _log($"wifi-adapter-failed type={exception.GetType().Name} message={exception.Message}");
        }

        var enabled = radio?.State == RadioState.On;
        string connectedSsid = string.Empty;
        var connectedBars = -1;
        if (adapter is not null && enabled)
        {
            try
            {
                var profile = await adapter.NetworkAdapter.GetConnectedProfileAsync();
                if (profile is { IsWlanConnectionProfile: true })
                {
                    connectedSsid = profile.WlanConnectionProfileDetails.GetConnectedSsid() ?? profile.ProfileName ?? string.Empty;
                    connectedBars = profile.GetSignalBars() ?? -1;
                }
            }
            catch
            {
            }
        }

        var savedProfiles = ReadSavedProfiles();
        lock (_state)
        {
            if (!enabled || DateTimeOffset.UtcNow - _networksAt > NetworkListLifetime)
            {
                _networks = [];
            }

            var networks = _networks
                .Where(network => !string.IsNullOrWhiteSpace(network.Ssid))
                .GroupBy(network => network.Ssid, StringComparer.Ordinal)
                .Select(group => group.OrderByDescending(network => network.NetworkRssiInDecibelMilliwatts).First())
                .Select(network => new WifiNetworkItem(
                    network.Ssid,
                    network.SignalBars,
                    IsSecured(network),
                    savedProfiles.Contains(network.Ssid),
                    string.Equals(network.Ssid, connectedSsid, StringComparison.Ordinal),
                    network.ChannelCenterFrequencyInKilohertz >= 5_000_000 ? (network.ChannelCenterFrequencyInKilohertz >= 5_925_000 ? "6 GHz" : "5 GHz") : "2.4 GHz"))
                .OrderByDescending(item => item.Connected)
                .ThenByDescending(item => item.Saved)
                .ThenByDescending(item => item.SignalBars)
                .ThenBy(item => item.Ssid, StringComparer.CurrentCultureIgnoreCase)
                .Take(20)
                .ToArray();

            return new WifiSnapshot(
                Available: radio is not null || adapter is not null,
                Enabled: enabled,
                AccessDenied: _accessDenied,
                ConnectedSsid: connectedSsid,
                SignalBars: connectedBars,
                Scanning: _scanning,
                ConnectingSsid: _connectingSsid,
                Message: _message,
                Networks: networks);
        }
    }

    private static bool IsSecured(WiFiAvailableNetwork network)
        => network.SecuritySettings.NetworkAuthenticationType is not
            (NetworkAuthenticationType.Open80211 or NetworkAuthenticationType.None);

    private static HashSet<string> ReadSavedProfiles()
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (var profile in NetworkInformation.GetConnectionProfiles())
            {
                if (profile.IsWlanConnectionProfile && !string.IsNullOrEmpty(profile.ProfileName))
                {
                    names.Add(profile.ProfileName);
                }
            }
        }
        catch
        {
        }

        return names;
    }
}

public sealed record WifiSnapshot(
    bool Available,
    bool Enabled,
    bool AccessDenied,
    string ConnectedSsid,
    int SignalBars,
    bool Scanning,
    string ConnectingSsid,
    string Message,
    IReadOnlyList<WifiNetworkItem> Networks);

public sealed record WifiNetworkItem(string Ssid, int SignalBars, bool Secured, bool Saved, bool Connected, string Band);
