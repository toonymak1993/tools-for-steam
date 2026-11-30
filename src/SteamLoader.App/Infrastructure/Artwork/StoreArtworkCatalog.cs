using System.Globalization;
using System.Text.Json;
using SteamLoader.App.Infrastructure.StoreSync;

namespace SteamLoader.App.Infrastructure.Artwork;

/// <summary>
/// The store's own artwork for an OmniLibrary game on the TFS Artworks page:
/// Xbox catalog images (poster, key art, hero, logo), Epic key images from
/// Legendary's local metadata, GOG's vertical cover, background and icon, and
/// the libretro box art of ROMs. Every type the store has goes into its tab.
/// </summary>
public sealed class StoreArtworkCatalog
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(12);
    private readonly HttpClient _httpClient;

    public StoreArtworkCatalog(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public static IReadOnlyDictionary<string, IReadOnlyList<ArtworkPickerAsset>> Empty { get; } =
        new Dictionary<string, IReadOnlyList<ArtworkPickerAsset>>();

    internal static string StoreLabel(string storeId) => storeId switch
    {
        "xbox-game-pass" => "Xbox",
        "epic-games" => "Epic Games",
        "gog-galaxy" => "GOG",
        OmniLibraryRomSystemRegistry.StoreId => "libretro",
        _ => "Store",
    };

    public async Task<IReadOnlyDictionary<string, IReadOnlyList<ArtworkPickerAsset>>> GetAsync(
        string storeId,
        string gameId,
        string imageUrl,
        CancellationToken cancellationToken)
    {
        var builder = new Builder(StoreLabel(storeId));
        try
        {
            switch (storeId)
            {
                case "xbox-game-pass":
                    await AddXboxAsync(builder, gameId, cancellationToken).ConfigureAwait(false);
                    break;
                case "epic-games":
                    AddEpicKeyImages(builder, ReadLegendaryMetadata(gameId));
                    break;
                case "gog-galaxy":
                    await AddGogAsync(builder, gameId, cancellationToken).ConfigureAwait(false);
                    break;
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException or IOException &&
                                           !cancellationToken.IsCancellationRequested)
        {
            // The store is unreachable: offer what the library already knows.
        }

        // The cover OmniLibrary already uses (libretro box art for ROMs).
        builder.Add("grid_p", imageUrl, null, null, "Library cover");
        return builder.Build();
    }

    internal static void AddXboxImages(Builder builder, JsonElement localizedProperties)
    {
        if (!localizedProperties.TryGetProperty("Images", out var images) || images.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var image in images.EnumerateArray())
        {
            var uri = ReadString(image, "Uri");
            var purpose = ReadString(image, "ImagePurpose");
            var width = ReadInt(image, "Width");
            var height = ReadInt(image, "Height");
            var url = uri.StartsWith("//", StringComparison.Ordinal) ? $"https:{uri}" : uri;
            var type = purpose switch
            {
                "Poster" or "BrandedKeyArt" => "grid_p",
                "SuperHeroArt" => "hero",
                "TitledHeroArt" or "FeaturePromotionalWideArt" => "grid_l",
                "Logo" => "logo",
                "BoxArt" or "FeaturePromotionalSquareArt" or "Tile" => "icon",
                _ => string.Empty,
            };
            if (type.Length > 0)
            {
                builder.Add(type, url, width, height, purpose);
            }

            // Steam stretches its hero; Xbox's wide titled art also works as one.
            if (purpose == "TitledHeroArt")
            {
                builder.Add("hero", url, width, height, purpose);
            }
        }
    }

    internal static void AddEpicKeyImages(Builder builder, JsonElement metadata)
    {
        if (metadata.ValueKind != JsonValueKind.Object ||
            !metadata.TryGetProperty("keyImages", out var keyImages) ||
            keyImages.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var image in keyImages.EnumerateArray())
        {
            var type = ReadString(image, "type");
            var url = ReadString(image, "url");
            var width = ReadInt(image, "width");
            var height = ReadInt(image, "height");
            var target = type switch
            {
                "DieselGameBoxTall" or "OfferImageTall" or "DieselStoreFrontTall" => "grid_p",
                "DieselGameBox" or "OfferImageWide" or "DieselStoreFrontWide" => "grid_l",
                "DieselGameBoxLogo" => "logo",
                "Thumbnail" or "CodeRedemption_340x440" => "icon",
                _ => string.Empty,
            };
            if (target.Length > 0)
            {
                builder.Add(target, url, width, height, type);
            }

            if (type is "DieselGameBox" or "OfferImageWide")
            {
                builder.Add("hero", url, width, height, type);
            }
        }
    }

    private async Task AddXboxAsync(Builder builder, string productId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(productId) || productId.Length > 32 || !productId.All(char.IsLetterOrDigit))
        {
            return;
        }

        var culture = CultureInfo.CurrentUICulture;
        var market = new RegionInfo(culture.Name.Contains('-') ? culture.Name : "en-US").TwoLetterISORegionName;
        var json = await GetStringAsync(
            $"https://displaycatalog.mp.microsoft.com/v7.0/products?bigIds={productId}&market={market}&languages={culture.Name},en-US&MS-CV=DGU1mcuYo0WMMp",
            cancellationToken).ConfigureAwait(false);
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.TryGetProperty("Products", out var products) &&
            products.ValueKind == JsonValueKind.Array &&
            products.GetArrayLength() > 0 &&
            products[0].TryGetProperty("LocalizedProperties", out var localized) &&
            localized.ValueKind == JsonValueKind.Array &&
            localized.GetArrayLength() > 0)
        {
            AddXboxImages(builder, localized[0]);
        }
    }

    private async Task AddGogAsync(Builder builder, string gameId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(gameId) || !gameId.All(char.IsDigit))
        {
            return;
        }

        var releaseTask = GetStringAsync($"https://gamesdb.gog.com/platforms/gog/external_releases/{gameId}", cancellationToken);
        var productTask = GetStringAsync($"https://api.gog.com/products/{gameId}", cancellationToken);
        try
        {
            using var release = JsonDocument.Parse(await releaseTask.ConfigureAwait(false));
            if (release.RootElement.TryGetProperty("game", out var game) && game.ValueKind == JsonValueKind.Object)
            {
                builder.Add("grid_p", FormatGogImage(ReadNested(game, "vertical_cover", "url_format")), null, null, "Vertical cover");
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException)
        {
        }

        using var product = JsonDocument.Parse(await productTask.ConfigureAwait(false));
        if (product.RootElement.TryGetProperty("images", out var images) && images.ValueKind == JsonValueKind.Object)
        {
            builder.Add("hero", NormalizeGogUrl(ReadString(images, "background")), null, null, "Background");
            builder.Add("grid_l", NormalizeGogUrl(ReadString(images, "logo2x")), null, null, "Store banner");
            builder.Add("icon", NormalizeGogUrl(ReadString(images, "icon")), null, null, "Icon");
        }
    }

    internal static string FormatGogImage(string urlFormat)
    {
        return string.IsNullOrWhiteSpace(urlFormat)
            ? string.Empty
            : urlFormat.Replace("{formatter}", string.Empty, StringComparison.Ordinal)
                .Replace("{ext}", "jpg", StringComparison.Ordinal);
    }

    internal static string NormalizeGogUrl(string value)
    {
        return value.StartsWith("//", StringComparison.Ordinal) ? $"https:{value}" : value;
    }

    private static JsonElement ReadLegendaryMetadata(string appName)
    {
        if (string.IsNullOrWhiteSpace(appName) ||
            appName.Any(character => !(char.IsLetterOrDigit(character) || character is '-' or '_' or '.')))
        {
            return default;
        }

        var path = Path.Combine(ManagedLegendaryHelper.ConfigDirectory, "metadata", $"{appName}.json");
        if (!File.Exists(path))
        {
            return default;
        }

        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.TryGetProperty("metadata", out var metadata)
            ? metadata.Clone()
            : default;
    }

    private async Task<string> GetStringAsync(string url, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);
        using var response = await _httpClient.GetAsync(url, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
    }

    private static string ReadNested(JsonElement element, string first, string second)
    {
        return element.TryGetProperty(first, out var inner) && inner.ValueKind == JsonValueKind.Object
            ? ReadString(inner, second)
            : string.Empty;
    }

    private static string ReadString(JsonElement element, string name)
    {
        return element.ValueKind == JsonValueKind.Object &&
               element.TryGetProperty(name, out var value) &&
               value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;
    }

    private static int? ReadInt(JsonElement element, string name)
    {
        return element.ValueKind == JsonValueKind.Object &&
               element.TryGetProperty(name, out var value) &&
               value.ValueKind == JsonValueKind.Number &&
               value.TryGetInt32(out var number) &&
               number > 0
            ? number
            : null;
    }

    internal sealed class Builder(string storeLabel)
    {
        private readonly Dictionary<string, List<ArtworkPickerAsset>> _items = new(StringComparer.Ordinal)
        {
            ["grid_p"] = [],
            ["grid_l"] = [],
            ["hero"] = [],
            ["logo"] = [],
            ["icon"] = [],
        };

        public void Add(string type, string url, int? width, int? height, string label)
        {
            if (!_items.TryGetValue(type, out var list) ||
                !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                uri.Scheme != Uri.UriSchemeHttps ||
                list.Any(asset => asset.Url == url))
            {
                return;
            }

            var mime = uri.AbsolutePath.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "image/png" : "image/jpeg";
            list.Add(new ArtworkPickerAsset(
                $"store:{type}:{list.Count}",
                "store",
                url,
                url,
                width,
                height,
                mime,
                "official",
                false,
                storeLabel,
                0,
                false,
                false,
                $"{storeLabel} · {label}"));
        }

        public IReadOnlyDictionary<string, IReadOnlyList<ArtworkPickerAsset>> Build()
        {
            return _items.ToDictionary(
                entry => entry.Key,
                entry => (IReadOnlyList<ArtworkPickerAsset>)entry.Value.ToArray(),
                StringComparer.Ordinal);
        }
    }
}
