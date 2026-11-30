using System.Net;
using System.Text.Json;
using SteamLoader.App.Infrastructure.SystemInfo;
using SteamLoader.App.Infrastructure.SystemTools;

namespace SteamLoader.App.Hosting;

/// <summary>
/// <c>/api/system-info/*</c>: battery, temperatures and fans for Steam's Performance tab,
/// Wi-Fi and Bluetooth for Steam's Quick Settings tab (system-info-tab.js).
/// </summary>
internal static class SystemInfoApiEndpoints
{
    private const string RoutePrefix = "/api/system-info/";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static async Task<bool> TryHandleAsync(
        HttpListenerRequest request,
        HttpListenerResponse response,
        SystemInfoServices? services,
        CancellationToken cancellationToken)
    {
        var path = request.Url?.AbsolutePath;
        if (path is null || !path.StartsWith(RoutePrefix, StringComparison.Ordinal))
        {
            return false;
        }

        if (services is null)
        {
            await WriteAsync(response, HttpStatusCode.ServiceUnavailable, new { message = "System information is not available." }, cancellationToken);
            return true;
        }

        var isPost = request.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase);
        try
        {
            object result;
            switch (path[RoutePrefix.Length..])
            {
                case "sensors" when !isPost:
                    result = services.Sensors.Read();
                    break;
                case "wifi" when !isPost:
                    result = await services.Wifi.GetStateAsync(cancellationToken);
                    break;
                case "wifi/enabled" when isPost:
                    result = await services.Wifi.SetEnabledAsync((await ReadAsync<BoolValue>(request, cancellationToken))?.Value ?? true, cancellationToken);
                    break;
                case "wifi/scan" when isPost:
                    result = await services.Wifi.StartScanAsync(cancellationToken);
                    break;
                case "wifi/connect" when isPost:
                {
                    var body = await ReadAsync<WifiConnectValue>(request, cancellationToken);
                    result = await services.Wifi.ConnectAsync(body?.Ssid ?? string.Empty, body?.Password, cancellationToken);
                    break;
                }
                case "wifi/disconnect" when isPost:
                    result = await services.Wifi.DisconnectAsync(cancellationToken);
                    break;
                case "bluetooth" when !isPost:
                    // During a scan the watchers keep the list current; a refresh would drop nothing but costs time.
                    var snapshot = services.Bluetooth.GetSnapshot();
                    result = snapshot.Scanning || !string.IsNullOrEmpty(snapshot.PairingDeviceId)
                        ? snapshot
                        : await services.Bluetooth.RefreshAsync(cancellationToken);
                    break;
                case "bluetooth/enabled" when isPost:
                    result = await services.Bluetooth.SetEnabledAsync((await ReadAsync<BoolValue>(request, cancellationToken))?.Value ?? true, cancellationToken);
                    break;
                case "bluetooth/scan" when isPost:
                    result = await services.Bluetooth.StartScanAsync(cancellationToken);
                    break;
                case "bluetooth/pair" when isPost:
                    result = await services.Bluetooth.PairAsync((await ReadAsync<StringValue>(request, cancellationToken))?.Value ?? string.Empty, cancellationToken);
                    break;
                case "bluetooth/unpair" when isPost:
                    result = await services.Bluetooth.UnpairAsync((await ReadAsync<StringValue>(request, cancellationToken))?.Value ?? string.Empty, cancellationToken);
                    break;
                default:
                    await WriteAsync(response, HttpStatusCode.NotFound, new { message = "Unknown system information route." }, cancellationToken);
                    return true;
            }

            await WriteAsync(response, HttpStatusCode.OK, result, cancellationToken);
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or JsonException or
                                              TimeoutException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            await WriteAsync(response, HttpStatusCode.BadRequest, new { message = exception.Message }, cancellationToken);
        }

        return true;
    }

    private static async Task<T?> ReadAsync<T>(HttpListenerRequest request, CancellationToken cancellationToken) =>
        await JsonSerializer.DeserializeAsync<T>(request.InputStream, JsonOptions, cancellationToken);

    private static async Task WriteAsync(HttpListenerResponse response, HttpStatusCode statusCode, object payload, CancellationToken cancellationToken)
    {
        response.StatusCode = (int)statusCode;
        response.ContentType = "application/json; charset=utf-8";
        await using var output = response.OutputStream;
        await JsonSerializer.SerializeAsync(output, payload, payload.GetType(), JsonOptions, cancellationToken);
    }

    private sealed record BoolValue(bool Value);

    private sealed record StringValue(string? Value);

    private sealed record WifiConnectValue(string? Ssid, string? Password);
}

/// <summary>Backends of the system rows in Steam's Quick Access tabs.</summary>
internal sealed record SystemInfoServices(SystemSensorReader Sensors, WifiService Wifi, BluetoothDeviceService Bluetooth);
