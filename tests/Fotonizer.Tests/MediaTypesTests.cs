using Fotonizer.Core.Media;

namespace Fotonizer.Tests;

public class MediaTypesTests
{
    [Theory]
    [InlineData("photo.cr3", true)]
    [InlineData("photo.CR2", true)]
    [InlineData("photo.nef", true)]
    [InlineData("photo.arw", true)]
    [InlineData("photo.dng", true)]
    [InlineData("photo.jpg", false)]
    [InlineData("clip.mp4", false)]
    public void IsRaw_DetectsRawExtensions(string fileName, bool expected)
    {
        Assert.Equal(expected, MediaTypes.IsRaw(fileName));
    }
}
