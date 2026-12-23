using System.IO;
using Xunit;

namespace RavenHud.Tests;

public class MapCatalogTests
{
    private static MapCatalog LoadCatalog()
    {
        MapCatalog catalog = new();
        string recDir = Path.Combine(AppContext.BaseDirectory, "recognition");
        catalog.EnsureLoaded(recDir);
        Assert.NotEmpty(catalog.Maps);
        return catalog;
    }

    [Fact]
    public void MatchFromOcrText_ExactAndSpecificity_PrefersRpdEastWing()
    {
        MapCatalog catalog = LoadCatalog();

        MapEntry? east = catalog.MatchFromOcrText("RACCOON CITY POLICE STATION EAST WING");
        MapEntry? west = catalog.MatchFromOcrText("Raccoon City Police Station West Wing");
        MapEntry? coal = catalog.MatchFromOcrText("Coal Tower — The MacMillan Estate");

        Assert.NotNull(east);
        Assert.Contains("East", east!.NameEn, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(west);
        Assert.Contains("West", west!.NameEn, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(coal);
        Assert.Equal("Coal Tower", coal!.NameEn);
    }

    [Fact]
    public void MatchFromOcrText_SupportsRussianAndAliasesAndFuzzyOcrTypos()
    {
        MapCatalog catalog = LoadCatalog();

        MapEntry? ru = catalog.MatchFromOcrText("Угольная башня");
        MapEntry? alias = catalog.MatchFromOcrText("RPD East");
        MapEntry? fuzzy = catalog.MatchFromOcrText("M0unt Orm0nd Res0rt"); // 0 instead of o

        Assert.NotNull(ru);
        Assert.Equal("Coal Tower", ru!.NameEn);
        Assert.NotNull(alias);
        Assert.Contains("East", alias!.NameEn, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(fuzzy);
        Assert.Equal("Mount Ormond Resort", fuzzy!.NameEn);
    }

    [Fact]
    public void MatchFromOcrText_RejectsNoiseOrTooShortText()
    {
        MapCatalog catalog = LoadCatalog();

        Assert.Null(catalog.MatchFromOcrText(null));
        Assert.Null(catalog.MatchFromOcrText("abc"));
        Assert.Null(catalog.MatchFromOcrText("Completely Unrelated Random Words"));
    }

    [Fact]
    public void AllMaps_HaveNonEmptyAnchor12Ru()
    {
        MapCatalog catalog = LoadCatalog();

        Assert.Equal(47, catalog.Maps.Count);
        foreach (MapEntry map in catalog.Maps)
        {
            Assert.False(string.IsNullOrWhiteSpace(map.Anchor12Ru), $"Empty anchor12Ru for {map.Id}");
            Assert.True(map.Anchor12Ru.Length <= 60, $"Anchor12Ru too long ({map.Anchor12Ru.Length}) for {map.Id}: {map.Anchor12Ru}");
        }
    }

    [Fact]
    public void MatchFromOcrText_MatchesAmericanTreatmentTheaterAndTwoLineIntroTitles()
    {
        MapCatalog catalog = LoadCatalog();

        MapEntry? lery = catalog.MatchFromOcrText("LÉRY'S MEMORIAL INSTITUTE - TREATMENT THEATER");
        MapEntry? coalEn = catalog.MatchFromOcrText("THE MACMILLAN ESTATE\nCOAL TOWER");
        MapEntry? coalRu = catalog.MatchFromOcrText("ПОМЕСТЬЕ МАКМИЛЛАН\nУГОЛЬНАЯ БАШНЯ");
        MapEntry? leryRu = catalog.MatchFromOcrText("МЕМОРИАЛЬНЫЙ ИНСТИТУТ ЛЭРИ\nЛЕЧЕБНЫЙ ЗАЛ");
        MapEntry? midwich = catalog.MatchFromOcrText("SILENT HILL\nMIDWICH ELEMENTARY SCHOOL");

        Assert.Equal("treatment-theatre", lery?.Id);
        Assert.Equal("coal-tower", coalEn?.Id);
        Assert.Equal("coal-tower", coalRu?.Id);
        Assert.Equal("treatment-theatre", leryRu?.Id);
        Assert.Equal("midwich-elementary-school", midwich?.Id);
    }

    [Fact]
    public void IntroMapScanState_EnforcesLoadingWindowThrottleMaxAttemptsAndBoostLifecycle()
    {
        IntroMapScanState state = new();

        // Gameplay without prior Loading does not trigger intro scan.
        Assert.False(state.ShouldScanIntro(ScreenKind.Gameplay, autoOcrEnabled: true, mapAlreadyDetected: false, nowTicks: 1000));

        // Arm on Loading -> first Gameplay scan starts immediately.
        state.OnLoadingScreen();
        Assert.False(state.ShouldScanIntro(ScreenKind.Loading, autoOcrEnabled: true, mapAlreadyDetected: false, nowTicks: 2000));
        Assert.True(state.ShouldScanIntro(ScreenKind.Gameplay, autoOcrEnabled: true, mapAlreadyDetected: false, nowTicks: 3000));
        Assert.False(state.ShouldScanIntro(ScreenKind.Gameplay, autoOcrEnabled: true, mapAlreadyDetected: false, nowTicks: 4000)); // < 1.5s
        Assert.True(state.ShouldScanIntro(ScreenKind.Gameplay, autoOcrEnabled: true, mapAlreadyDetected: false, nowTicks: 4500));

        // Exhaust remaining 4 attempts (total 6 max).
        long t = 4500;
        for (int i = 0; i < 4; i++)
        {
            t += IntroMapScanState.ScanIntervalMs;
            Assert.True(state.ShouldScanIntro(ScreenKind.Gameplay, autoOcrEnabled: true, mapAlreadyDetected: false, nowTicks: t));
        }
        Assert.False(state.ShouldScanIntro(ScreenKind.Gameplay, autoOcrEnabled: true, mapAlreadyDetected: false, nowTicks: t + IntroMapScanState.ScanIntervalMs));

        // Window timeout stops scanning even with attempts left.
        state.OnLoadingScreen();
        Assert.True(state.ShouldScanIntro(ScreenKind.Gameplay, autoOcrEnabled: true, mapAlreadyDetected: false, nowTicks: 10_000));
        Assert.False(state.ShouldScanIntro(ScreenKind.Gameplay, autoOcrEnabled: true, mapAlreadyDetected: false, nowTicks: 10_000 + IntroMapScanState.ScanWindowMs + 1));

        // Detection closes intro window and enables 12s boost.
        state.OnLoadingScreen();
        Assert.True(state.ShouldScanIntro(ScreenKind.Gameplay, autoOcrEnabled: true, mapAlreadyDetected: false, nowTicks: 30_000));
        state.OnMapDetected(boostEnabled: true, nowTicks: 30_500);
        Assert.False(state.ShouldScanIntro(ScreenKind.Gameplay, autoOcrEnabled: true, mapAlreadyDetected: false, nowTicks: 33_000));
        Assert.True(state.IsIntroBoostActive(boostEnabled: true, nowTicks: 30_500 + IntroMapScanState.BoostDurationMs - 1));
        Assert.False(state.IsIntroBoostActive(boostEnabled: false, nowTicks: 31_000));
        Assert.True(state.ConsumeExpiredBoost(30_500 + IntroMapScanState.BoostDurationMs));
        Assert.False(state.IsIntroBoostActive(boostEnabled: true, nowTicks: 30_500 + IntroMapScanState.BoostDurationMs));
        Assert.False(state.ConsumeExpiredBoost(30_500 + IntroMapScanState.BoostDurationMs + 500));

        // Reset/Loading clears boost and blocks scan when disabled or map already detected.
        state.OnMapDetected(boostEnabled: true, nowTicks: 50_000);
        Assert.True(state.IsIntroBoostActive(boostEnabled: true, nowTicks: 51_000));
        state.OnLoadingScreen();
        Assert.False(state.IsIntroBoostActive(boostEnabled: true, nowTicks: 51_000));
        Assert.False(state.ShouldScanIntro(ScreenKind.Gameplay, autoOcrEnabled: false, mapAlreadyDetected: false, nowTicks: 52_000));
        Assert.False(state.ShouldScanIntro(ScreenKind.Gameplay, autoOcrEnabled: true, mapAlreadyDetected: true, nowTicks: 52_000));
    }

    [Fact]
    public void CustomMapsCache_CountsResolvesAndInvalidatesInTempDir()
    {
        MapCatalog catalog = LoadCatalog();
        MapEntry coalTower = catalog.Maps.First(m => m.NameEn == "Coal Tower");

        string tempDir = Path.Combine(Path.GetTempPath(), $"RavenHud-MapTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            Assert.Equal(0, catalog.CountCustomMapFiles(tempDir));
            Assert.Null(catalog.ResolveCustomMapImage(coalTower, tempDir));

            string coalPath = Path.Combine(tempDir, "Coal Tower.webp");
            File.WriteAllBytes(coalPath, [0x52, 0x49, 0x46, 0x46]);

            // Cached as 0 until InvalidateCustomMapsCache() is called
            Assert.Equal(0, catalog.CountCustomMapFiles(tempDir));

            catalog.InvalidateCustomMapsCache();
            Assert.Equal(1, catalog.CountCustomMapFiles(tempDir));
            Assert.Equal(coalPath, catalog.ResolveCustomMapImage(coalTower, tempDir));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
