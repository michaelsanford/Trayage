using Trayage.Core.Updates;

namespace Trayage.Core.Tests;

public sealed class AppVersionTests
{
    [Theory]
    [InlineData("v1.2.3", 1, 2, 3, null)]
    [InlineData("1.2.3", 1, 2, 3, null)]
    [InlineData("V2.0.10", 2, 0, 10, null)]
    [InlineData("1.2.3+abc123def", 1, 2, 3, null)]
    [InlineData("v1.2.3-rc.1+sha", 1, 2, 3, "rc.1")]
    [InlineData("0.0.1-dry.42", 0, 0, 1, "dry.42")]
    [InlineData("1.0.0.0", 1, 0, 0, null)]
    public void TryParse_ValidVersions_ParsesComponents(
        string raw, int major, int minor, int patch, string? prerelease)
    {
        var ok = AppVersion.TryParse(raw, out var version);

        Assert.True(ok);
        Assert.Equal(major, version.Major);
        Assert.Equal(minor, version.Minor);
        Assert.Equal(patch, version.Patch);
        Assert.Equal(prerelease, version.Prerelease);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("1.2")]
    [InlineData("1.2.3.4")]
    [InlineData("1.2.3-")]
    [InlineData("not-a-version")]
    public void TryParse_InvalidVersions_ReturnsFalse(string? raw)
    {
        Assert.False(AppVersion.TryParse(raw, out _));
    }

    [Theory]
    [InlineData("1.0.0", "v1.0.1", true)]
    [InlineData("1.0.0", "v1.1.0", true)]
    [InlineData("1.0.0", "v2.0.0", true)]
    [InlineData("1.2.3-rc.1", "v1.2.3", true)]
    [InlineData("1.2.3-rc.1", "v1.2.3-rc.2", true)]
    [InlineData("1.2.3-rc.2", "v1.2.3-rc.10", true)]
    [InlineData("1.0.0", "v1.0.0", false)]
    [InlineData("v1.2.0", "1.2.0+build99", false)]
    [InlineData("1.2.0", "v1.1.9", false)]
    [InlineData("1.2.3", "v1.2.3-rc.1", false)]
    [InlineData("unknown", "v1.2.3", false)]
    [InlineData("1.0.0", "invalid", false)]
    public void IsNewer_ComparesSemVerCorrectly(string current, string candidate, bool expected)
    {
        Assert.Equal(expected, AppVersion.IsNewer(current, candidate));
    }

    [Fact]
    public void NormalizeDisplay_StripsBuildMetadataOrFallsBackToAssemblyVersion()
    {
        Assert.Equal("1.4.2", AppVersion.NormalizeDisplay("1.4.2+abcdef123", new Version(1, 0, 0, 0)));
        Assert.Equal("1.4.2-rc.1", AppVersion.NormalizeDisplay("1.4.2-rc.1+abcdef", null));
        Assert.Equal("2.1.3", AppVersion.NormalizeDisplay(null, new Version(2, 1, 3, 0)));
        Assert.Equal("unknown", AppVersion.NormalizeDisplay(null, null));
    }
}
