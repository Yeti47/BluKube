using BluKube.Server.Core.Engine.YtDlp;

namespace BluKube.Server.Tests.Core.Engine;

[Trait("Category", "Unit")]
public sealed class YtDlpClientTests
{
    [Fact]
    public void ParseSearchResults_MapsEntries_AndSkipsJunk()
    {
        // Shape of `--flat-playlist --print "%(.{...})j"` output; fields that
        // are null are omitted by yt-dlp.
        const string stdout = """
            {"id": "rFZHOHl-L8A", "title": "lofi hip hop radio 📚", "channel": "Lofi Girl", "uploader": "Lofi Girl", "live_status": "is_live"}
            {"id": "inmtIsvuLQ0", "title": "cozy winter music", "uploader": "Lofi Girl", "duration": 3948.5}
            not json
            {"id": "UCxxxxxxxxxxxxxxxxxxxxxx", "title": "a channel"}
            {"id": "n61ULEU7CO0"}
            """;

        var items = YtDlpClient.ParseSearchResults(stdout);

        Assert.Equal(3, items.Count);
        Assert.Equal(
            new MediaItem(
                "lofi hip hop radio 📚",
                "Lofi Girl",
                "https://www.youtube.com/watch?v=rFZHOHl-L8A",
                TimeSpan.Zero
            ),
            items[0]
        );
        Assert.Equal("Lofi Girl", items[1].Channel);
        Assert.Equal(TimeSpan.FromSeconds(3948.5), items[1].Duration);
        Assert.Equal(
            new MediaItem(
                "Unknown title",
                "Unknown channel",
                "https://www.youtube.com/watch?v=n61ULEU7CO0",
                TimeSpan.Zero
            ),
            items[2]
        );
    }

    [Fact]
    public void ParseResolved_ReadsStreamHeadersAndAvailability()
    {
        const string stdout = """
            {"id": "dQw4w9WgXcQ", "title": "Song", "url": "https://rr3.googlevideo.com/videoplayback?itag=251", "http_headers": {"User-Agent": "Mozilla/5.0", "Accept-Language": "en-us"}, "duration": 213, "is_live": false, "available_at": 1797371336}
            """;
        var now = DateTimeOffset.FromUnixTimeSeconds(1797371330);

        var (media, availableAt) = YtDlpClient.ParseResolved(stdout, "dQw4w9WgXcQ", now);

        Assert.Equal("Song", media.Title);
        Assert.Equal(
            "https://rr3.googlevideo.com/videoplayback?itag=251",
            media.StreamUrl.AbsoluteUri
        );
        Assert.Equal("Mozilla/5.0", media.HttpHeaders["user-agent"]);
        Assert.Equal(TimeSpan.FromSeconds(213), media.Duration);
        Assert.False(media.IsLive);
        Assert.Equal(now, media.ResolvedAt);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1797371336), availableAt);
    }

    [Fact]
    public void ParseResolved_LiveStream_HasNoDuration()
    {
        const string stdout =
            """{"url": "https://manifest.googlevideo.com/hls_playlist/index.m3u8", "is_live": true, "duration": 12}""";

        var (media, availableAt) = YtDlpClient.ParseResolved(
            stdout,
            "rFZHOHl-L8A",
            DateTimeOffset.UnixEpoch
        );

        Assert.True(media.IsLive);
        Assert.Equal(TimeSpan.Zero, media.Duration);
        Assert.Null(availableAt);
    }

    [Theory]
    [InlineData("""{"url": "file:///etc/passwd"}""")]
    [InlineData("""{"url": "http://insecure.example/a"}""")]
    [InlineData("""{"title": "no url"}""")]
    [InlineData("")]
    public void ParseResolved_RejectsMissingOrNonHttpsUrls(string stdout)
    {
        Assert.Throws<InvalidOperationException>(() =>
            YtDlpClient.ParseResolved(stdout, "dQw4w9WgXcQ", DateTimeOffset.UnixEpoch)
        );
    }

    [Fact]
    public void DescribeError_PrefersYtDlpErrorLines()
    {
        const string stderr = """
            [youtube] abc: Downloading webpage
            WARNING: something minor
            ERROR: [youtube] dQw4w9WgXcQ: Video unavailable
            """;

        Assert.Equal("[youtube] dQw4w9WgXcQ: Video unavailable", YtDlpClient.DescribeError(stderr));
        Assert.Equal("boom", YtDlpClient.DescribeError("boom\n"));
    }
}
