using Xunit;

namespace RavenHud.Tests;

public class PlayerOcrServiceTests
{
    [Theory]
    [InlineData("VITTORIO TOS...", "Vittorio Toscano")]
    [InlineData("vittorio toscano 73 ms", "Vittorio Toscano")]
    [InlineData("MEG THOMAS", "Meg Thomas")]
    [InlineData("a2", "A2")]
    [InlineData("2b 45 ms", "2B")]
    [InlineData("9s", "9S")]
    [InlineData("FELIX RICHTER 112 MS", "Felix Richter")]
    [InlineData("...", null)]
    [InlineData("x", null)]
    public void NormalizeCharacterName_ExpandsKnownAndPreservesShortCodesAndStripsPing(string raw, string? expected)
    {
        Assert.Equal(expected, PlayerOcrService.NormalizeCharacterName(raw));
    }

    [Fact]
    public void PickBestNickname_PrefersCyrillicWhenUniqueCyrillicLettersPresent()
    {
        // Contains unique Cyrillic letters ('П', 'и', 'ц') -> Russian OCR wins
        Assert.Equal("Птица", PlayerOcrService.PickBestNickname("IImuua 45 ms", "Птица 45 ms"));
        // Only homoglyph letters ('В','о','р','о','н') -> English OCR stays primary
        Assert.Equal("BopoH", PlayerOcrService.PickBestNickname("BopoH 45 ms", "Ворон 45 ms"));
        Assert.Equal("Straze", PlayerOcrService.PickBestNickname("Straze 60 ms", "8traze 60 ms"));
        Assert.Equal("Алексей", PlayerOcrService.PickBestNickname("", "Алексей"));
        Assert.Equal("PlayerOne", PlayerOcrService.PickBestNickname("PlayerOne", ""));
        Assert.Null(PlayerOcrService.PickBestNickname("   ", "|"));
    }
}
