using Fotonizer.Core.Models;

namespace Fotonizer.Tests;

public class AppSettingsTests
{
    [Fact]
    public void NetworkUploadCache_IsEnabledByDefault()
    {
        var settings = new AppSettings();
        settings.Normalize();
        Assert.True(settings.SpoolNetworkUploads);
    }

    [Fact]
    public void UploadCacheDirectory_IsTrimmed()
    {
        var settings = new AppSettings { UploadCacheDirectory = "  C:\\PhotoCache  " };
        settings.Normalize();
        Assert.Equal("C:\\PhotoCache", settings.UploadCacheDirectory);
    }

    [Theory]
    [InlineData(null, "zh-CN")]
    [InlineData("", "zh-CN")]
    [InlineData("en", "en-US")]
    [InlineData("en-US", "en-US")]
    [InlineData("zh-CN", "zh-CN")]
    [InlineData("fr-FR", "zh-CN")]
    public void Language_IsNormalized(string? input, string expected)
    {
        var settings = new AppSettings { Language = input! };
        settings.Normalize();
        Assert.Equal(expected, settings.Language);
    }
}
