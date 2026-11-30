using System.Net;
using System.Text.Json;
using SteamLoader.App.Infrastructure.PerfTab;

namespace SteamLoader.App.Hosting;

/// <summary>
/// <c>/api/lossless/*</c>: Lossless Scaling rows in Steam's Performance tab
/// (perf-tab.js): state, settings and "scale the game in front".
/// </summary>
internal static class LosslessScalingApiEndpoints
{
    private const string RoutePrefix = "/api/lossless/";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static async Task<bool> TryHandleAsync(
        HttpListenerRequest request,
        HttpListenerResponse response,
        LosslessScalingService? service,
        CancellationToken cancellationToken)
    {
        var path = request.Url?.AbsolutePath;
        if (path is null || !path.StartsWith(RoutePrefix, StringComparison.Ordinal))
        {
            return false;
        }

        if (service is null)
        {
            await WriteAsync(response, HttpStatusCode.ServiceUnavailable, new { message = "Lossless Scaling control is not available." }, cancellationToken);
            return true;
        }

        var isPost = request.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase);
        try
        {
            switch (path[RoutePrefix.Length..])
            {
                case "state" when !isPost:
                    await WriteAsync(response, HttpStatusCode.OK, service.GetState(), cancellationToken);
                    return true;
                case "settings" when isPost:
                {
                    var update = await JsonSerializer.DeserializeAsync<LosslessScalingUpdate>(request.InputStream, JsonOptions, cancellationToken)
                                 ?? new LosslessScalingUpdate();
                    // Closing and restarting Lossless Scaling takes a few seconds.
                    var state = await Task.Run(() => service.Apply(update), cancellationToken);
                    await WriteAsync(response, HttpStatusCode.OK, state, cancellationToken);
                    return true;
                }
                case "scale" when isPost:
                {
                    var state = await Task.Run(service.ScaleForegroundGame, cancellationToken);
                    await WriteAsync(response, HttpStatusCode.OK, state, cancellationToken);
                    return true;
                }
            }

            await WriteAsync(response, HttpStatusCode.NotFound, new { message = "Unknown Lossless Scaling route." }, cancellationToken);
            return true;
        }
        catch (JsonException)
        {
            await WriteAsync(response, HttpStatusCode.BadRequest, new { message = "The request body is not valid JSON." }, cancellationToken);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or System.Xml.XmlException)
        {
            await WriteAsync(response, HttpStatusCode.Conflict, new { message = exception.Message }, cancellationToken);
            return true;
        }
    }

    private static async Task WriteAsync(HttpListenerResponse response, HttpStatusCode statusCode, object payload, CancellationToken cancellationToken)
    {
        response.StatusCode = (int)statusCode;
        response.ContentType = "application/json; charset=utf-8";
        await using var output = response.OutputStream;
        await JsonSerializer.SerializeAsync(output, payload, payload.GetType(), JsonOptions, cancellationToken);
    }
}
