using BluKube.Server.Configuration;
using BluKube.Server.Core.Domain;
using BluKube.Server.Core.Engine.Audio;
using BluKube.Server.Core.Engine.YtDlp;
using BluKube.Server.Core.Playback;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BluKube.Server.Tests.Core.Engine;

/// <summary>
/// End-to-end checks against real YouTube with the real tools: search,
/// resolve, decode, and the paced player on top. Run inside the server image
/// or anywhere yt-dlp (with deno) and ffmpeg 8.1+ are installed.
/// </summary>
[Trait("Category", "Integration")]
public sealed class YtDlpEngineIntegrationTests
{
    // A short, long-lived Creative Commons clip; swap it if it ever rots.
    private const string SampleVideoId = "YE7VzlLtp-4";

    private static readonly IOptions<MediaEngineOptions> Options =
        Microsoft.Extensions.Options.Options.Create(
            new MediaEngineOptions
            {
                YtDlpPath = ExternalToolsFactAttribute.YtDlp,
                FfmpegPath = ExternalToolsFactAttribute.Ffmpeg,
            }
        );

    private static YtDlpClient Client() => new(Options, NullLogger<YtDlpClient>.Instance);

    [ExternalToolsFact]
    public async Task Search_ReturnsPlayableItems()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        var items = await Client().SearchAsync("big buck bunny", 5, cts.Token);

        Assert.NotEmpty(items);
        Assert.True(items.Count <= 5);
        Assert.All(
            items,
            i =>
                Assert.StartsWith(
                    "https://www.youtube.com/watch?v=",
                    i.Url,
                    StringComparison.Ordinal
                )
        );
    }

    [ExternalToolsFact]
    public async Task Resolve_ThenDecode_YieldsPcmFromStartAndFromSeekPoint()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var media = await Client().ResolveAsync(SampleVideoId, cts.Token);
        var factory = new FfmpegPcmSourceFactory(Options, NullLogger<FfmpegPcmSource>.Instance);

        Assert.True(media.Duration > TimeSpan.FromSeconds(30));
        foreach (var start in new[] { TimeSpan.Zero, TimeSpan.FromSeconds(20) })
        {
            await using var source = factory.Open(media, start);
            var buffer = new byte[AudioFormat.PcmBytesPerFrame * 50]; // one second
            await source.Pcm.ReadExactlyAsync(buffer, cts.Token);
            Assert.Contains(buffer, b => b != 0);
        }
    }

    [ExternalToolsFact]
    public async Task Player_PlaysPausesSeeksAndResumes()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var client = Client();
        await using var player = new StreamingMediaPlayer(
            client,
            new FfmpegPcmSourceFactory(Options, NullLogger<FfmpegPcmSource>.Instance),
            NullLogger<StreamingMediaPlayer>.Instance
        );

        var packets = 0;
        var audio = Task.Run(async () =>
        {
            try
            {
                await foreach (var _ in player.AudioPackets(cts.Token))
                    Interlocked.Increment(ref packets);
            }
            catch (OperationCanceledException) { }
        });

        var playing = await player.PlayAsync(SampleVideoId, cts.Token);
        Assert.True(playing.IsPlaying);

        await Task.Delay(TimeSpan.FromSeconds(2), cts.Token);
        var paused = await player.PauseAsync(cts.Token);
        Assert.False(paused.IsPlaying);
        // ~2 s of real-time audio: paced, not dumped as fast as ffmpeg decodes.
        Assert.InRange(Volatile.Read(ref packets), 70, 130);
        Assert.InRange(paused.Position, TimeSpan.FromSeconds(1.4), TimeSpan.FromSeconds(2.6));

        var seeked = await player.SeekToAsync(TimeSpan.FromSeconds(30), cts.Token);
        Assert.False(seeked.IsPlaying);
        Assert.Equal(TimeSpan.FromSeconds(30), seeked.Position);

        var resumed = await player.ResumeAsync(cts.Token);
        Assert.True(resumed.IsPlaying);
        Assert.True(resumed.Position >= TimeSpan.FromSeconds(30));

        cts.Cancel();
        await audio;
    }
}
