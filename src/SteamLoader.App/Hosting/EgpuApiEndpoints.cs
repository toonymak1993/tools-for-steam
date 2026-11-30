using System.Net;
using System.Text.Json;
using SteamLoader.App.Infrastructure.Egpu;

namespace SteamLoader.App.Hosting;

/// <summary>
/// <c>/api/egpu/*</c> for the eGPU page in the TFS Quick Access tab. Scans
/// (device tree, DXCore, display paths) and admin prompts run off the request
/// thread.
/// </summary>
internal static class EgpuApiEndpoints
{
    public const string RoutePrefix = "/api/egpu";

    private const int MaxBodyBytes = 16 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static bool Handles(string? path) =>
        path is not null &&
        (path.Equals(RoutePrefix, StringComparison.Ordinal) ||
         path.StartsWith(RoutePrefix + "/", StringComparison.Ordinal));

    /// <summary>Returns false when the request is not an eGPU route.</summary>
    public static async Task<bool> TryHandleAsync(
        HttpListenerRequest request,
        HttpListenerResponse response,
        EgpuService? service,
        CancellationToken cancellationToken)
    {
        var path = request.Url?.AbsolutePath;
        if (!Handles(path))
        {
            return false;
        }

        if (service is null)
        {
            await WriteAsync(response, HttpStatusCode.ServiceUnavailable, new { message = "eGPU support is not available." }, cancellationToken);
            return true;
        }

        if (request.ContentLength64 > MaxBodyBytes)
        {
            await WriteAsync(response, HttpStatusCode.RequestEntityTooLarge, new { message = "The request is too large." }, cancellationToken);
            return true;
        }

        var isGet = request.HttpMethod.Equals("GET", StringComparison.OrdinalIgnoreCase);
        var isPost = request.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase);
        var query = request.QueryString;
        try
        {
            switch (path)
            {
                case "/api/egpu/state" when isGet:
                    await WriteAsync(response, HttpStatusCode.OK, await Task.Run(service.GetSnapshot, cancellationToken), cancellationToken);
                    return true;

                case "/api/egpu/switch" when isPost:
                    await WriteAsync(response, HttpStatusCode.OK, await service.SwitchDisplayAsync(query["target"] ?? string.Empty, cancellationToken), cancellationToken);
                    return true;

                case "/api/egpu/disconnect" when isPost:
                    await WriteAsync(response, HttpStatusCode.OK, await service.DisconnectAsync(cancellationToken), cancellationToken);
                    return true;

                case "/api/egpu/connect" when isPost:
                    await WriteAsync(response, HttpStatusCode.OK, await service.ConnectAsync(cancellationToken), cancellationToken);
                    return true;

                case "/api/egpu/settings" when isPost:
                {
                    var update = await JsonSerializer.DeserializeAsync<EgpuSettingsUpdate>(request.InputStream, JsonOptions, cancellationToken)
                        ?? new EgpuSettingsUpdate(null, null);
                    await WriteAsync(response, HttpStatusCode.OK, await Task.Run(() => service.SaveSettings(update), cancellationToken), cancellationToken);
                    return true;
                }

                case "/api/egpu/game-gpu" when isPost:
                {
                    var body = await JsonSerializer.DeserializeAsync<GameGpuRequest>(request.InputStream, JsonOptions, cancellationToken);
                    if (string.IsNullOrWhiteSpace(body?.ExecutablePath))
                    {
                        await WriteAsync(response, HttpStatusCode.BadRequest, new { message = "The game's program file is missing." }, cancellationToken);
                        return true;
                    }

                    await WriteAsync(
                        response,
                        HttpStatusCode.OK,
                        await Task.Run(() => service.SetGameGpu(body.ExecutablePath, body.Title ?? string.Empty, body.Preference ?? "auto"), cancellationToken),
                        cancellationToken);
                    return true;
                }

                case "/api/egpu/checks" when isGet:
                    await WriteAsync(response, HttpStatusCode.OK, await Task.Run(service.RunChecks, cancellationToken), cancellationToken);
                    return true;

                case "/api/egpu/fix" when isPost:
                    await WriteAsync(response, HttpStatusCode.OK, await service.FixAsync(query["id"] ?? string.Empty, cancellationToken), cancellationToken);
                    return true;
            }

            await WriteAsync(response, HttpStatusCode.NotFound, new { message = "Unknown eGPU route." }, cancellationToken);
            return true;
        }
        catch (JsonException)
        {
            await WriteAsync(response, HttpStatusCode.BadRequest, new { message = "The request body is not valid JSON." }, cancellationToken);
            return true;
        }
        catch (InvalidOperationException exception)
        {
            await WriteAsync(response, HttpStatusCode.BadRequest, new { message = exception.Message }, cancellationToken);
            return true;
        }
    }

    private static async Task WriteAsync(
        HttpListenerResponse response,
        HttpStatusCode statusCode,
        object payload,
        CancellationToken cancellationToken)
    {
        response.StatusCode = (int)statusCode;
        response.ContentType = "application/json; charset=utf-8";
        await using var output = response.OutputStream;
        await JsonSerializer.SerializeAsync(output, payload, payload.GetType(), JsonOptions, cancellationToken);
    }

    private sealed record GameGpuRequest(string? ExecutablePath, string? Title, string? Preference);
}
