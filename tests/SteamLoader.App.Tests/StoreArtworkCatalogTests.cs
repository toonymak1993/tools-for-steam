using System.Text.Json;
using SteamLoader.App.Infrastructure.Artwork;
using Xunit;

namespace SteamLoader.App.Tests;

public sealed class StoreArtworkCatalogTests
{
    [Fact]
    public void XboxImages_LandInTheirSteamSlots()
    {
        using var document = JsonDocument.Parse("""
            {"Images":[
              {"ImagePurpose":"Poster","Uri":"//store-images.s-microsoft.com/image/poster","Width":1440,"Height":2160},
              {"ImagePurpose":"SuperHeroArt","Uri":"//store-images.s-microsoft.com/image/hero","Width":3840,"Height":2160},
              {"ImagePurpose":"TitledHeroArt","Uri":"//store-images.s-microsoft.com/image/titled","Width":1920,"Height":1080},
              {"ImagePurpose":"Logo","Uri":"//store-images.s-microsoft.com/image/logo","Width":300,"Height":300},
              {"ImagePurpose":"Screenshot","Uri":"//store-images.s-microsoft.com/image/shot","Width":3840,"Height":2160},
              {"ImagePurpose":"BoxArt","Uri":"http://insecure.example/box","Width":1080,"Height":1080}
            ]}
            """);
        var builder = new StoreArtworkCatalog.Builder("Xbox");

        StoreArtworkCatalog.AddXboxImages(builder, document.RootElement);
        var result = builder.Build();

        Assert.Equal("https://store-images.s-microsoft.com/image/poster", Assert.Single(result["grid_p"]).Url);
        Assert.Equal(["https://store-images.s-microsoft.com/image/hero", "https://store-images.s-microsoft.com/image/titled"], result["hero"].Select(asset => asset.Url));
        Assert.Single(result["grid_l"]);
        Assert.Single(result["logo"]);
        Assert.Empty(result["icon"]); // http is refused
        Assert.All(result.Values.SelectMany(items => items), asset =>
        {
            Assert.Equal("store", asset.Source);
            Assert.StartsWith("Xbox · ", asset.Label);
        });
    }

    [Fact]
    public void EpicKeyImages_LandInTheirSteamSlots()
    {
        using var document = JsonDocument.Parse("""
            {"keyImages":[
              {"type":"DieselGameBoxTall","url":"https://cdn1.epicgames.com/tall.jpg","width":1200,"height":1600},
              {"type":"DieselGameBox","url":"https://cdn1.epicgames.com/wide.jpg","width":2560,"height":1440},
              {"type":"DieselGameBoxLogo","url":"https://cdn1.epicgames.com/logo.png","width":800,"height":400},
              {"type":"Screenshot","url":"https://cdn1.epicgames.com/shot.jpg"}
            ]}
            """);
        var builder = new StoreArtworkCatalog.Builder("Epic Games");

        StoreArtworkCatalog.AddEpicKeyImages(builder, document.RootElement);
        var result = builder.Build();

        Assert.Equal("https://cdn1.epicgames.com/tall.jpg", Assert.Single(result["grid_p"]).Url);
        Assert.Equal("https://cdn1.epicgames.com/wide.jpg", Assert.Single(result["grid_l"]).Url);
        Assert.Equal("https://cdn1.epicgames.com/wide.jpg", Assert.Single(result["hero"]).Url);
        Assert.Equal("image/png", Assert.Single(result["logo"]).Mime);
    }

    [Fact]
    public void GogImageAddressesAreCompleted()
    {
        Assert.Equal(
            "https://images.gog.com/abc.jpg?namespace=gamesdb",
            StoreArtworkCatalog.FormatGogImage("https://images.gog.com/abc{formatter}.{ext}?namespace=gamesdb"));
        Assert.Equal(string.Empty, StoreArtworkCatalog.FormatGogImage(""));
        Assert.Equal("https://images.gog-statics.com/bg.jpg", StoreArtworkCatalog.NormalizeGogUrl("//images.gog-statics.com/bg.jpg"));
    }

    [Fact]
    public void StoreLabels()
    {
        Assert.Equal("Xbox", StoreArtworkCatalog.StoreLabel("xbox-game-pass"));
        Assert.Equal("GOG", StoreArtworkCatalog.StoreLabel("gog-galaxy"));
        Assert.Equal("Store", StoreArtworkCatalog.StoreLabel("other"));
    }
}
