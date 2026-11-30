using System.Text.Json;
using SteamLoader.App.Infrastructure.StoreSync;
using Xunit;

namespace SteamLoader.App.Tests;

public sealed class OmniLibraryInstallOptionsTests
{
    private static readonly IReadOnlyList<(string Root, string Label, long FreeBytes)> Drives =
    [
        (@"C:\", "C:", 50L * 1024 * 1024 * 1024),
        (@"D:\", "Games (D:)", 900L * 1024 * 1024 * 1024),
    ];

    [Fact]
    public void Locations_StartWithTheStoreDefaultAndOfferAGamesFolderOnOtherDrives()
    {
        var locations = UnifySteamLauncher.BuildInstallLocations(@"C:\Users\Player\Games", "Epic", null, Drives);

        Assert.Equal([@"C:\Users\Player\Games", @"D:\Games\Epic"], locations.Select(location => location.Path));
        Assert.True(locations[0].IsDefault);
        Assert.Equal("C: (default) · C:\\Users\\Player\\Games", locations[0].Label);
        Assert.Equal(900L * 1024 * 1024 * 1024, locations[1].FreeBytes);
    }

    [Fact]
    public void ParseGogLanguages_AddsTheSharedFilesToEveryLanguage()
    {
        using var info = JsonDocument.Parse("""
            {"size":{"*":{"download_size":10,"disk_size":1000},
                     "en-US":{"download_size":2,"disk_size":200},
                     "de-DE":{"download_size":3,"disk_size":300},
                     "bad lang":{"disk_size":5}},
             "dlcs":[{"id":"1"},{"id":"2"}]}
            """);

        var languages = UnifySteamLauncher.ParseGogInstallLanguages(info.RootElement);

        Assert.Equal(2, languages.Count);
        Assert.Equal(1300, languages.Single(language => language.Code == "de-DE").DiskBytes);
        Assert.Equal(1200, languages.Single(language => language.Code == "en-US").DiskBytes);
    }

    [Theory]
    [InlineData(new[] { "en-US", "de-DE", "fr-FR" }, "fr-FR", "de-DE", "fr-FR")]
    [InlineData(new[] { "en-US", "de-DE" }, null, "de-DE", "de-DE")]
    [InlineData(new[] { "en-US", "de-DE" }, null, "de-AT", "de-DE")]
    [InlineData(new[] { "en-US", "pl-PL" }, null, "ja-JP", "en-US")]
    [InlineData(new[] { "pl-PL", "ru-RU" }, null, "ja-JP", "pl-PL")]
    public void PickLanguage_PrefersRememberedThenWindowsThenEnglish(
        string[] available,
        string? remembered,
        string windows,
        string expected)
    {
        Assert.Equal(expected, UnifySteamLauncher.PickInstallLanguage(available, remembered, windows));
    }

    [Theory]
    [InlineData("de-DE", "de-DE")]
    [InlineData("en", "en")]
    [InlineData("zh-Hans-CN", "zh-Hans-CN")]
    [InlineData("--lang", "")]
    [InlineData("de DE", "")]
    [InlineData(null, "")]
    public void NormalizeLanguage_AcceptsLanguageTagsOnly(string? value, string expected)
    {
        Assert.Equal(expected, OmniLibraryInstallChoices.NormalizeLanguage(value));
    }

    [Theory]
    [InlineData("relative\\folder")]
    [InlineData(@"\\server\share\Games")]
    [InlineData(@"C:\")]
    [InlineData("")]
    public void NormalizeBasePath_RefusesUnsafeLocations(string value)
    {
        Assert.Equal(string.Empty, OmniLibraryInstallChoices.NormalizeBasePath(value));
    }

    [Fact]
    public void NormalizeBasePath_KeepsAFolderOnALocalDrive()
    {
        var folder = Path.Combine(Path.GetTempPath(), "tfs-install-choice");
        Assert.Equal(Path.GetFullPath(folder), OmniLibraryInstallChoices.NormalizeBasePath(folder + "\\"));
    }

    [Fact]
    public void Choices_AreRememberedPerStoreAndGame()
    {
        var original = OmniLibraryInstallChoices.FilePath;
        var directory = Directory.CreateTempSubdirectory("tfs-install-choices-");
        try
        {
            OmniLibraryInstallChoices.FilePath = Path.Combine(directory.FullName, "install-choices.json");
            OmniLibraryInstallChoices.Set(
                "GOG-Galaxy",
                "1207658924",
                new OmniLibraryInstallChoice(@"D:\Games\GOG", "de-DE", false, DateTimeOffset.UnixEpoch));

            var choice = OmniLibraryInstallChoices.Get("gog-galaxy", "1207658924");

            Assert.NotNull(choice);
            Assert.Equal(@"D:\Games\GOG", choice!.BasePath);
            Assert.Equal("de-DE", choice.Language);
            Assert.False(choice.IncludeDlc);
            Assert.Null(OmniLibraryInstallChoices.Get("epic-games", "1207658924"));
        }
        finally
        {
            OmniLibraryInstallChoices.FilePath = original;
            directory.Delete(recursive: true);
        }
    }
}
