using PhotoBooth.Core;
using Xunit;

namespace PhotoBooth.Tests;

public sealed class SmokeTests
{
    [Fact]
    public void SupportedImageExtensions_MatchLegacyWhitelist()
    {
        Assert.True(Constants.IsSupportedImage("IMG_0001.HEIC"));
        Assert.True(Constants.IsSupportedImage("photo.jpg"));
        Assert.True(Constants.IsSupportedImage("pic.avif"));
        Assert.False(Constants.IsSupportedImage("video.mp4"));
    }
}
