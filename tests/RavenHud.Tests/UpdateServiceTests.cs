using System.IO;
using Xunit;

namespace RavenHud.Tests;

public class UpdateServiceTests
{
    [Theory]
    [InlineData("v1.5.0", 1, 5, 0)]
    [InlineData("1.5.0", 1, 5, 0)]
    [InlineData("v2.1.3-beta.1", 2, 1, 3)]
    [InlineData(" 1.2 ", 1, 2, 0)]
    public void ParseTagVersion_ParsesValidTags(string tag, int major, int minor, int build)
    {
        Version? v = UpdateService.ParseTagVersion(tag);
        Assert.NotNull(v);
        Assert.Equal(new Version(major, minor, build), v);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("release")]
    [InlineData("v1")]
    [InlineData("vX.Y.Z")]
    public void ParseTagVersion_ReturnsNullForInvalidTags(string? tag)
    {
        Assert.Null(UpdateService.ParseTagVersion(tag));
    }

    [Fact]
    public void ParseSha256FromSumsText_HandlesMultipleFormats()
    {
        string sha1 = new('a', 64);
        string sha2 = new('B', 64);

        // Single-hash .sha256 file
        Assert.Equal(sha1, UpdateService.ParseSha256FromSumsText($"{sha1}\n", "RavenHUD-win-x64.zip"));

        // SHA256SUMS.txt with comments, binary asterisk, and paths
        string sums = $"""
            # release checksums
            {sha1}  dist/RavenHUD-win-x64.zip
            {sha2} *RavenHUD-Setup-1.5.0.exe
            """;

        Assert.Equal(sha1, UpdateService.ParseSha256FromSumsText(sums, "RavenHUD-win-x64.zip"));
        Assert.Equal(sha2.ToLowerInvariant(), UpdateService.ParseSha256FromSumsText(sums, "RavenHUD-Setup-1.5.0.exe"));
        Assert.Null(UpdateService.ParseSha256FromSumsText(sums, "OtherFile.zip"));
        Assert.Null(UpdateService.ParseSha256FromSumsText("not-a-valid-sha  RavenHUD-win-x64.zip", "RavenHUD-win-x64.zip"));
    }

    [Fact]
    public async Task IntegrityVerification_RejectsMissingOrInvalidSha256WithoutDownloading()
    {
        UpdateInfo missingSha = new(
            TagName: "v9.9.9",
            ParsedVersion: new Version(9, 9, 9),
            Title: "v9.9.9",
            Changelog: "",
            ReleaseUrl: "https://example.invalid/release",
            PublishedAt: null,
            DownloadUrl: "https://example.invalid/RavenHUD-win-x64.zip",
            AssetSize: 100,
            ExpectedSha256: null,
            IsNewer: true,
            InstallerAssetName: "RavenHUD-Setup-9.9.9.exe",
            InstallerDownloadUrl: "https://example.invalid/RavenHUD-Setup-9.9.9.exe",
            InstallerSize: 100,
            InstallerExpectedSha256: "short-invalid-sha");

        Assert.False(missingSha.HasValidZipSha256);
        Assert.False(missingSha.HasValidInstallerSha256);
        Assert.False(UpdateService.IsValidSha256Hex("zzzz" + new string('0', 60)));
        Assert.True(UpdateService.IsValidSha256Hex(new string('f', 64)));

        string sandbox = Path.Combine(Path.GetTempPath(), $"RavenHud-upd-test-{Guid.NewGuid():N}");
        (bool zipOk, string zipErr) = await UpdateService.DownloadAndStageUpdateAsync(
            missingSha, sandbox, Path.Combine(sandbox, "RavenHud.exe"), 0, launchScript: false, progress: null);
        Assert.False(zipOk);
        Assert.Contains("SHA-256", zipErr);

        (bool setupOk, string setupErr) = await UpdateService.DownloadAndLaunchInstallerAsync(missingSha, progress: null);
        Assert.False(setupOk);
        Assert.Contains("SHA-256", setupErr);
    }
}
