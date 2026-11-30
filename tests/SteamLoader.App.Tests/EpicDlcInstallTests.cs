using System.Text.Json;
using SteamLoader.App.Infrastructure.StoreSync;
using Xunit;

namespace SteamLoader.App.Tests;

public sealed class EpicDlcInstallTests
{
    private const string Library = """
        [
          {
            "app_name": "Base",
            "app_title": "Base Game",
            "asset_infos": { "Windows": { "app_name": "Base", "build_version": "1.0" } },
            "metadata": { "id": "base-catalog" },
            "dlcs": [
              { "app_name": "ExpansionOne", "asset_infos": { "Windows": { "app_name": "ExpansionOne" } } },
              { "app_name": "SkinPack", "asset_infos": {} },
              { "app_name": "MacOnly", "asset_infos": { "Mac": { "app_name": "MacOnly" } } }
            ]
          },
          {
            "app_name": "ExpansionTwo",
            "asset_infos": { "Windows": { "app_name": "ExpansionTwo" } },
            "metadata": { "id": "dlc-two", "mainGameItem": { "id": "base-catalog" } }
          },
          {
            "app_name": "EntitlementOnly",
            "asset_infos": {},
            "metadata": { "id": "dlc-three", "mainGameItem": { "id": "base-catalog" } }
          }
        ]
        """;

    [Fact]
    public void InstallableDlc_ComesFromNestedAndTopLevelEntriesWithWindowsFiles()
    {
        using var document = JsonDocument.Parse(Library);
        var topLevel = UnifySteamService.CollectEpicTopLevelDlc(document.RootElement);
        var baseGame = document.RootElement[0];

        var names = UnifySteamService.GetEpicInstallableDlcAppNames(baseGame, "base-catalog", topLevel);

        Assert.Equal(["ExpansionOne", "ExpansionTwo"], names);
    }

    [Fact]
    public void InstallableDlc_IsEmptyForAGameWithoutDlc()
    {
        using var document = JsonDocument.Parse("""[{"app_name":"Solo","metadata":{"id":"solo"}}]""");
        var topLevel = UnifySteamService.CollectEpicTopLevelDlc(document.RootElement);

        Assert.Empty(UnifySteamService.GetEpicInstallableDlcAppNames(document.RootElement[0], "solo", topLevel));
    }

    [Fact]
    public void MissingDlc_SkipsInstalledAndDuplicateEntries()
    {
        var installed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Base", "expansionone" };

        var missing = UnifySteamLauncher.GetMissingEpicDlcAppNames(
            ["ExpansionOne", "ExpansionTwo", "expansiontwo", " ", "ExpansionThree"],
            installed);

        Assert.Equal(["ExpansionTwo", "ExpansionThree"], missing);
        Assert.Empty(UnifySteamLauncher.GetMissingEpicDlcAppNames(null, installed));
    }

    [Theory]
    [InlineData(0, "Installed.")]
    [InlineData(1, "Installed. One DLC could not be downloaded; the next Install request retries it.")]
    [InlineData(3, "Installed. 3 DLC could not be downloaded; the next Install request retries them.")]
    public void InstalledStatus_NamesFailedDlc(int failed, string expected)
    {
        Assert.Equal(expected, UnifySteamLauncher.DescribeEpicInstalled(failed));
    }

    [Fact]
    public void CacheEntries_KeepTheirDlcThroughJson()
    {
        var entry = new UnifySteamGameCacheEntry { Id = "Base", DlcAppNames = ["ExpansionOne"] };

        var copy = JsonSerializer.Deserialize<UnifySteamGameCacheEntry>(JsonSerializer.Serialize(entry))!;
        var legacy = JsonSerializer.Deserialize<UnifySteamGameCacheEntry>("""{"Id":"Old"}""")!;

        Assert.Equal(["ExpansionOne"], copy.DlcAppNames);
        Assert.Empty(legacy.DlcAppNames);
    }
}
