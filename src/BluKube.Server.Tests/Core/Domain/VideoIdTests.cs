using BluKube.Server.Core.Domain;

namespace BluKube.Server.Tests.Core.Domain;

[Trait("Category", "Unit")]
public sealed class VideoIdTests
{
    [Theory]
    [InlineData("dQw4w9WgXcQ", true)]
    [InlineData("YE7VzlLtp-4", true)]
    [InlineData("a_b-c_d-e_f", true)]
    [InlineData("dQw4w9WgXc", false)]
    [InlineData("dQw4w9WgXcQQ", false)]
    [InlineData("dQw4w9WgX/Q", false)]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ", false)]
    [InlineData("--exec=x", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsValid_AcceptsOnlyElevenCharIds(string? value, bool expected) =>
        Assert.Equal(expected, VideoId.IsValid(value));

    [Fact]
    public void ToWatchUrl_BuildsYouTubeUrl() =>
        Assert.Equal(
            "https://www.youtube.com/watch?v=dQw4w9WgXcQ",
            VideoId.ToWatchUrl("dQw4w9WgXcQ")
        );
}
