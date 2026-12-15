using BluKube.Server.Configuration;
using BluKube.Server.Core.Domain;
using BluKube.Server.Core.Engine.Audio;

namespace BluKube.Server.Tests.Core.Engine;

[Trait("Category", "Unit")]
public sealed class FfmpegPcmSourceTests
{
    private static ResolvedMedia Media(
        bool live = false,
        Dictionary<string, string>? headers = null
    ) =>
        new(
            "dQw4w9WgXcQ",
            "Song",
            new Uri("https://rr3.googlevideo.com/videoplayback?itag=251"),
            headers ?? new() { ["User-Agent"] = "Mozilla/5.0", ["Accept-Language"] = "en-us" },
            live ? TimeSpan.Zero : TimeSpan.FromMinutes(3),
            live,
            DateTimeOffset.UnixEpoch
        );

    [Fact]
    public void Arguments_SeekSendHeadersBoundRequests_AndOutputContractPcm()
    {
        var args = FfmpegPcmSource.BuildArguments(
            new MediaEngineOptions(),
            Media(),
            TimeSpan.FromSeconds(83.5)
        );

        Assert.Equal("83.5", ValueOf(args, "-ss"));
        Assert.Equal("Mozilla/5.0", ValueOf(args, "-user_agent"));
        Assert.Equal("Accept-Language: en-us\r\n", ValueOf(args, "-headers"));
        Assert.Equal("1048576", ValueOf(args, "-request_size"));
        Assert.Equal("https,tls,tcp,hls,crypto", ValueOf(args, "-protocol_whitelist"));
        Assert.Equal("1", ValueOf(args, "-tls_verify"));
        // Input options must come before the input.
        Assert.True(args.ToList().IndexOf("-ss") < args.ToList().IndexOf("-i"));
        Assert.Equal(["-ac", "2", "-ar", "48000", "-f", "s16le", "pipe:1"], args.TakeLast(7));
    }

    [Fact]
    public void Arguments_LiveStreamOrZeroStart_DoNotSeek()
    {
        Assert.DoesNotContain(
            "-ss",
            FfmpegPcmSource.BuildArguments(new(), Media(live: true), TimeSpan.FromSeconds(10))
        );
        Assert.DoesNotContain("-ss", FfmpegPcmSource.BuildArguments(new(), Media(), TimeSpan.Zero));
    }

    [Fact]
    public void Arguments_RequestSizeZero_OmitsOptionsUnknownToOldFfmpeg()
    {
        var args = FfmpegPcmSource.BuildArguments(
            new MediaEngineOptions { HttpRequestSize = 0 },
            Media(),
            TimeSpan.Zero
        );

        Assert.DoesNotContain("-request_size", args);
        Assert.DoesNotContain("-initial_request_size", args);
    }

    [Fact]
    public void Arguments_DropHeadersThatWouldInjectExtraLines()
    {
        var args = FfmpegPcmSource.BuildArguments(
            new(),
            Media(headers: new() { ["X-Ok"] = "1", ["X-Bad"] = "a\r\nHost: evil" }),
            TimeSpan.Zero
        );

        Assert.Equal("X-Ok: 1\r\n", ValueOf(args, "-headers"));
    }

    private static string ValueOf(IReadOnlyList<string> args, string option)
    {
        var i = args.ToList().IndexOf(option);
        Assert.True(i >= 0, $"{option} missing");
        return args[i + 1];
    }
}
