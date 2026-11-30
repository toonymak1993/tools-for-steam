using System.Text.Json.Nodes;
using SteamLoader.App.Infrastructure.StoreSync;
using Xunit;

namespace SteamLoader.App.Tests;

public sealed class GogCloudSaveSyncTests
{
    private static readonly Dictionary<string, string> Folders = new(StringComparer.Ordinal)
    {
        ["INSTALL"] = @"D:\Games\GOG\1207658924",
        ["DOCUMENTS"] = @"C:\Users\Player\Documents",
        ["APPLICATION_DATA_ROAMING"] = @"C:\Users\Player\AppData\Roaming",
        ["APPLICATION_DATA_LOCAL"] = @"C:\Users\Player\AppData\Local",
        ["APPLICATION_DATA_LOCAL_LOW"] = @"C:\Users\Player\AppData\LocalLow",
        ["SAVED_GAMES"] = @"C:\Users\Player\Saved Games",
    };

    [Fact]
    public void ParseLocations_ReadsTheWindowsCloudStorageLocations()
    {
        var config = JsonNode.Parse("""
            {"content":{"Windows":{"cloudStorage":{"enabled":true,"locations":[
              {"name":"saves","location":"<?SAVED_GAMES?>/Studio/Game"},
              {"name":"settings","location":"<?APPLICATION_DATA_LOCAL?>/Studio/Game/config"}
            ]}},"MacOS":{"cloudStorage":{"enabled":true,"locations":[]}}}}
            """);

        var locations = GogCloudSaveSync.ParseLocations(config, "53185211580337183");

        Assert.NotNull(locations);
        Assert.Equal(["saves", "settings"], locations!.Select(location => location.Name));
        Assert.Equal("<?SAVED_GAMES?>/Studio/Game", locations[0].Template);
    }

    [Fact]
    public void ParseLocations_EnabledWithoutLocationsUsesGalaxysDefaultFolder()
    {
        var config = JsonNode.Parse("""{"content":{"Windows":{"cloudStorage":{"enabled":true,"locations":[]}}}}""");

        var location = Assert.Single(GogCloudSaveSync.ParseLocations(config, "4242")!);

        Assert.Equal(GogCloudSaveSync.DefaultLocationName, location.Name);
        Assert.Equal(
            @"C:\Users\Player\AppData\Local\GOG.com\Galaxy\Applications\4242\Storage\Shared\Files",
            GogCloudSaveSync.ResolveLocation(location.Template, Folders));
    }

    [Theory]
    [InlineData("""{"content":{"Windows":{"cloudStorage":{"enabled":false,"locations":[{"name":"a","location":"<?INSTALL?>/a"}]}}}}""")]
    [InlineData("""{"content":{"Windows":{}}}""")]
    [InlineData("""{}""")]
    public void ParseLocations_IsNullWithoutCloudStorage(string json)
    {
        Assert.Null(GogCloudSaveSync.ParseLocations(JsonNode.Parse(json), "1"));
    }

    [Theory]
    [InlineData("<?INSTALL?>/saves", @"D:\Games\GOG\1207658924\saves")]
    [InlineData("<?SAVED_GAMES?>/Studio/Game", @"C:\Users\Player\Saved Games\Studio\Game")]
    [InlineData("<?APPLICATION_DATA_LOCAL_LOW?>/Studio/Game/", @"C:\Users\Player\AppData\LocalLow\Studio\Game\")]
    [InlineData("<?DOCUMENTS?>/My Games/Game", @"C:\Users\Player\Documents\My Games\Game")]
    [InlineData("<?APPLICATION_DATA_ROAMING?>/Game", @"C:\Users\Player\AppData\Roaming\Game")]
    public void ResolveLocation_ReplacesGogsFolderPlaceholders(string template, string expected)
    {
        Assert.Equal(expected, GogCloudSaveSync.ResolveLocation(template, Folders));
    }

    [Theory]
    [InlineData("<?UNKNOWN_FOLDER?>/saves")]
    [InlineData("relative/path")]
    public void ResolveLocation_RefusesUnknownOrRelativeLocations(string template)
    {
        Assert.Equal(string.Empty, GogCloudSaveSync.ResolveLocation(template, Folders));
    }

    [Theory]
    [InlineData("1732620000.123456\n", 1732620000.123456)]
    [InlineData("some line\n1732620000.5\r\n", 1732620000.5)]
    public void ParseTimestamp_TakesTheLastStdoutLine(string stdout, double expected)
    {
        Assert.Equal(expected, GogCloudSaveSync.ParseTimestamp(stdout));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Nothing to do")]
    [InlineData("0")]
    public void ParseTimestamp_IgnoresOutputWithoutATimestamp(string stdout)
    {
        Assert.Null(GogCloudSaveSync.ParseTimestamp(stdout));
    }

    [Fact]
    public void IsConflict_RecognizesGogdlsConflictWarning()
    {
        Assert.True(GogCloudSaveSync.IsConflict("[CLOUD_SAVES] WARNING: Files in conflict force downloading or uploading of files"));
        Assert.False(GogCloudSaveSync.IsConflict("[CLOUD_SAVES] INFO: Nothing to do"));
    }

    [Fact]
    public void ReadClientId_ComesFromTheGoggameInfoFile()
    {
        var root = Directory.CreateTempSubdirectory("tfs-gog-saves-");
        try
        {
            File.WriteAllText(
                Path.Combine(root.FullName, "goggame-1207658924.info"),
                """{"gameId":"1207658924","clientId":"53185211580337183","name":"Game"}""");

            Assert.Equal("53185211580337183", GogCloudSaveSync.ReadClientId(root.FullName, "1207658924"));
            Assert.Equal(string.Empty, GogCloudSaveSync.ReadClientId(root.FullName, "1"));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
