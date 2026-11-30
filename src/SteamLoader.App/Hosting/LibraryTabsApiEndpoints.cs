using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SteamLoader.App.Hosting;

/// <summary>
/// <c>/api/library-tabs/config</c>: the Library Tabs layout (custom tabs with
/// filters, order and hidden tabs) as one JSON document in
/// <c>data\library-tabs.json</c>. The Quick Access page writes it,
/// library-tabs-core.js in Steam reads it. The document is validated and
/// normalized on the Steam side; here it only has to be a JSON object.
/// Idea from TabMaster (https://github.com/Tormak9970/TabMaster); fresh code.
/// </summary>
internal static class LibraryTabsApiEndpoints
{
    public const string RoutePrefix = "/api/library-tabs";

    private const int MaxBodyBytes = 256 * 1024;

    private static readonly object FileLock = new();

    public static bool Handles(string? path) =>
        path is not null &&
        (path.Equals(RoutePrefix, StringComparison.Ordinal) ||
         path.StartsWith(RoutePrefix + "/", StringComparison.Ordinal));

    /// <summary>Returns false when the request is not a Library Tabs route.</summary>
    public static async Task<bool> TryHandleAsync(
        HttpListenerRequest request,
        HttpListenerResponse response,
        string? configPath,
        CancellationToken cancellationToken)
    {
        var path = request.Url?.AbsolutePath;
        if (!Handles(path))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(configPath))
        {
            await WriteAsync(response, HttpStatusCode.ServiceUnavailable, "{\"message\":\"Library Tabs is not available.\"}", cancellationToken);
            return true;
        }

        var isGet = request.HttpMethod.Equals("GET", StringComparison.OrdinalIgnoreCase);
        var isPost = request.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase);
        if (path != RoutePrefix + "/config" || (!isGet && !isPost))
        {
            await WriteAsync(response, HttpStatusCode.NotFound, "{\"message\":\"Unknown Library Tabs route.\"}", cancellationToken);
            return true;
        }

        if (isGet)
        {
            await WriteAsync(response, HttpStatusCode.OK, Load(configPath), cancellationToken);
            return true;
        }

        if (request.ContentLength64 > MaxBodyBytes)
        {
            await WriteAsync(response, HttpStatusCode.RequestEntityTooLarge, "{\"message\":\"The layout is too large.\"}", cancellationToken);
            return true;
        }

        string body;
        using (var reader = new StreamReader(request.InputStream, Encoding.UTF8))
        {
            body = await reader.ReadToEndAsync(cancellationToken);
        }

        if (body.Length > MaxBodyBytes || !TryNormalize(body, out var normalized))
        {
            await WriteAsync(response, HttpStatusCode.BadRequest, "{\"message\":\"The layout is not a JSON object.\"}", cancellationToken);
            return true;
        }

        Save(configPath, normalized);
        await WriteAsync(response, HttpStatusCode.OK, normalized, cancellationToken);
        return true;
    }

    /// <summary>The saved layout, or an empty object (Steam's own row) when there is none.</summary>
    internal static string Load(string configPath)
    {
        try
        {
            lock (FileLock)
            {
                if (File.Exists(configPath) && TryNormalize(File.ReadAllText(configPath), out var normalized))
                {
                    return normalized;
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return "{}";
    }

    internal static void Save(string configPath, string json)
    {
        lock (FileLock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
            var temporary = configPath + ".tmp";
            File.WriteAllText(temporary, json, new UTF8Encoding(false));
            File.Move(temporary, configPath, overwrite: true);
        }
    }

    internal static bool TryNormalize(string? json, out string normalized)
    {
        normalized = "{}";
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            if (JsonNode.Parse(json) is not JsonObject document)
            {
                return false;
            }

            normalized = document.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static async Task WriteAsync(
        HttpListenerResponse response,
        HttpStatusCode statusCode,
        string json,
        CancellationToken cancellationToken)
    {
        response.StatusCode = (int)statusCode;
        response.ContentType = "application/json; charset=utf-8";
        var bytes = Encoding.UTF8.GetBytes(json);
        response.ContentLength64 = bytes.Length;
        await using var output = response.OutputStream;
        await output.WriteAsync(bytes, cancellationToken);
    }
}
