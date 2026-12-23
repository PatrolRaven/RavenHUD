using System.IO;
using Xunit;

namespace RavenHud.Tests;

public class KillerCatalogTests
{
    private static KillerCatalog LoadCatalog()
    {
        string recDir = FindRecognitionDir();
        KillerCatalog catalog = new();
        catalog.EnsureLoaded(recDir);
        return catalog;
    }

    private static string FindRecognitionDir()
    {
        string? dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && !string.IsNullOrWhiteSpace(dir); i++)
        {
            string candidate = Path.Combine(dir, "recognition");
            if (File.Exists(Path.Combine(candidate, "killers-catalog.json")))
                return candidate;
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new DirectoryNotFoundException("Could not locate recognition/killers-catalog.json");
    }

    [Fact]
    public void AllKillers_HaveCompleteMetadata()
    {
        KillerCatalog catalog = LoadCatalog();
        Assert.Equal(45, catalog.Killers.Count);

        foreach (KillerEntry killer in catalog.Killers)
        {
            Assert.False(string.IsNullOrWhiteSpace(killer.Id));
            Assert.False(string.IsNullOrWhiteSpace(killer.NameEn));
            Assert.False(string.IsNullOrWhiteSpace(killer.NameRu));
            Assert.False(string.IsNullOrWhiteSpace(killer.Speed));
            Assert.False(string.IsNullOrWhiteSpace(killer.TerrorRadius));
            Assert.False(string.IsNullOrWhiteSpace(killer.TipRu));
            Assert.True(killer.TipRu.Length <= 80, $"{killer.Id} tipRu too long: {killer.TipRu.Length}");
        }
    }

    [Theory]
    [InlineData("THE DEATHSLI...", "deathslinger")]
    [InlineData("THE DEATHSLI... 60 ms", "deathslinger")]
    [InlineData("THE WRAITH 180 ms", "wraith")]
    [InlineData("THE BLIGHT", "blight")]
    [InlineData("THE PIG", "pig")]
    [InlineData("THE ONI", "oni")]
    [InlineData("THE TERRIFIER", "terrifier")]
    [InlineData("THE SLASHER", "slasher")]
    [InlineData("THE JUDGMENT", "judgment")]
    [InlineData("RIZE KAMISHIRO", "ghoul")]
    [InlineData("HENRY CREEL", "first")]
    [InlineData("MEPHISTO", "nurse")]
    [InlineData("BELIAL", "dredge")]
    [InlineData("The Onryo", "onryo")]
    [InlineData("THE DEATHSLNGR", "deathslinger")]
    [InlineData("THE MASTERMlND", "mastermind")]
    public void MatchFromOcrText_MatchesExactPrefixAliasesAndFuzzy(string raw, string expectedId)
    {
        KillerCatalog catalog = LoadCatalog();
        KillerEntry? match = catalog.MatchFromOcrText(raw);
        Assert.NotNull(match);
        Assert.Equal(expectedId, match!.Id);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("60 ms")]
    [InlineData("164 ms")]
    [InlineData("28ms")]
    [InlineData("1234")]
    [InlineData("ab")]
    [InlineData("the")]
    [InlineData("???")]
    public void MatchFromOcrText_RejectsPingAndNoise(string? raw)
    {
        KillerCatalog catalog = LoadCatalog();
        Assert.Null(catalog.MatchFromOcrText(raw));
    }
}
