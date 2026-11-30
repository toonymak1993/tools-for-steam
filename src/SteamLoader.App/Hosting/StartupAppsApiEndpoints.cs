using System.Net;
using System.Text.Json;
using SteamLoader.App.Infrastructure.SystemTools;

namespace SteamLoader.App.Hosting;

/// <summary>
/// <c>/api/startup-apps/*</c> for the Startup Apps page (Settings, Console
/// Mode). Reading and switching run off the request thread because Task
/// Scheduler, the package list and an admin prompt can take a while.
/// </summary>
internal static class StartupAppsApiEndpoints
{
    public const string RoutePrefix = "/api/startup-apps";

    private const int MaxBodyBytes = 64 * 1024;
    private const int MaxChanges = 500;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static bool Handles(string? path) =>
        path is not null &&
        (path.Equals(RoutePrefix, StringComparison.Ordinal) ||
         path.StartsWith(RoutePrefix + "/", StringComparison.Ordinal));

    /// <summary>Returns false when the request is not a startup apps route.</summary>
    public static async Task<bool> TryHandleAsync(
        HttpListenerRequest request,
        HttpListenerResponse response,
        WindowsStartupAppsService? service,
        CancellationToken cancellationToken)
    {
        var path = request.Url?.AbsolutePath;
        if (!Handles(path))
        {
            return false;
        }

        if (service is null)
        {
            await WriteAsync(response, HttpStatusCode.ServiceUnavailable, new { message = "Startup apps are not available." }, cancellationToken);
            return true;
        }

        if (request.ContentLength64 > MaxBodyBytes)
        {
            await WriteAsync(response, HttpStatusCode.RequestEntityTooLarge, new { message = "The request is too large." }, cancellationToken);
            return true;
        }

        var isGet = request.HttpMethod.Equals("GET", StringComparison.OrdinalIgnoreCase);
        var isPost = request.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase);
        try
        {
            switch (path)
            {
                case "/api/startup-apps/state" when isGet:
                    await WriteAsync(response, HttpStatusCode.OK, await Task.Run(service.GetSnapshot, cancellationToken), cancellationToken);
                    return true;

                case "/api/startup-apps/set" when isPost:
                {
                    var update = await JsonSerializer.DeserializeAsync<SetStartupAppsRequest>(request.InputStream, JsonOptions, cancellationToken);
                    var changes = update?.Changes?
                        .Where(change => !string.IsNullOrWhiteSpace(change?.Id))
                        .Select(change => new StartupAppChange(change!.Id!.Trim(), change.Enabled))
                        .Take(MaxChanges)
                        .ToList();
                    if (changes is null || changes.Count == 0)
                    {
                        await WriteAsync(response, HttpStatusCode.BadRequest, new { message = "At least one startup app change is required." }, cancellationToken);
                        return true;
                    }

                    await WriteAsync(response, HttpStatusCode.OK, await Task.Run(() => service.SetEnabled(changes), cancellationToken), cancellationToken);
                    return true;
                }

                case "/api/startup-apps/disable-all" when isPost:
                    await WriteAsync(response, HttpStatusCode.OK, await Task.Run(service.DisableAll, cancellationToken), cancellationToken);
                    return true;
            }

            await WriteAsync(response, HttpStatusCode.NotFound, new { message = "Unknown startup apps route." }, cancellationToken);
            return true;
        }
        catch (JsonException)
        {
            await WriteAsync(response, HttpStatusCode.BadRequest, new { message = "The request body is not valid JSON." }, cancellationToken);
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

    private sealed record SetStartupAppsRequest(List<StartupAppChangeRequest?>? Changes);

    private sealed record StartupAppChangeRequest(string? Id, bool Enabled);
}
