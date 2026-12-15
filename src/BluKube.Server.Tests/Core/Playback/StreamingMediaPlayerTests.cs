using BluKube.Server.Core.Domain;
using BluKube.Server.Core.Engine.Audio;
using BluKube.Server.Core.Playback;
using Microsoft.Extensions.Logging.Abstractions;

namespace BluKube.Server.Tests.Core.Playback;

[Trait("Category", "Unit")]
public sealed class StreamingMediaPlayerTests
{
    private const string Video = "dQw4w9WgXcQ";
    private static readonly TimeSpan Frame = TimeSpan.FromMilliseconds(
        AudioFormat.FrameMilliseconds
    );

    [Fact]
    public async Task Play_ReportsPlaying_AndReleasesAudioAtPlaybackSpeed()
    {
        var sources = new FakeSources(_ => FakePcmSource.Endless());
        await using var player = CreatePlayer(new FakeResolver(), sources);
        using var cts = new CancellationTokenSource();
        var packets = CountPackets(player, cts.Token);

        var snapshot = await player.PlayAsync(Video, CancellationToken.None);
        await Task.Delay(500);
        cts.Cancel();

        Assert.Equal(Video, snapshot.VideoId);
        Assert.True(snapshot.IsPlaying);
        Assert.Equal(TimeSpan.FromMinutes(3), snapshot.Duration);
        // 500 ms is 25 frames; a decoder that isn't paced would emit thousands.
        Assert.InRange(await packets, 15, 40);
    }

    [Theory]
    [InlineData("")]
    [InlineData("https://evil.example/x")]
    [InlineData("dQw4w9WgXc")]
    [InlineData("dQw4w9WgXcQ&x")]
    public async Task Play_RejectsAnythingButAVideoId(string id)
    {
        var resolver = new FakeResolver();
        await using var player = CreatePlayer(
            resolver,
            new FakeSources(_ => FakePcmSource.Endless())
        );

        await Assert.ThrowsAsync<ArgumentException>(() =>
            player.PlayAsync(id, CancellationToken.None)
        );
        Assert.Equal(0, resolver.Calls);
    }

    [Fact]
    public async Task Pause_StopsDecoderAndFreezesPosition_ResumeContinuesFromThere()
    {
        var sources = new FakeSources(_ => FakePcmSource.Endless());
        await using var player = CreatePlayer(new FakeResolver(), sources);

        await player.PlayAsync(Video, CancellationToken.None);
        await Task.Delay(300);
        var paused = await player.PauseAsync(CancellationToken.None);

        Assert.False(paused.IsPlaying);
        Assert.True(paused.Position > TimeSpan.Zero);
        Assert.True(sources.Opened[0].Disposed);

        await Task.Delay(100);
        var resumed = await player.ResumeAsync(CancellationToken.None);

        Assert.True(resumed.IsPlaying);
        Assert.Equal(paused.Position, sources.Starts[1]);
    }

    [Fact]
    public async Task Seek_WhilePlaying_RestartsDecoderAtTarget()
    {
        var sources = new FakeSources(_ => FakePcmSource.Endless());
        await using var player = CreatePlayer(new FakeResolver(), sources);
        await player.PlayAsync(Video, CancellationToken.None);

        var snapshot = await player.SeekToAsync(TimeSpan.FromSeconds(42), CancellationToken.None);

        Assert.Equal([TimeSpan.Zero, TimeSpan.FromSeconds(42)], sources.Starts);
        Assert.True(snapshot.IsPlaying);
        Assert.InRange(snapshot.Position, TimeSpan.FromSeconds(42), TimeSpan.FromSeconds(43));
    }

    [Fact]
    public async Task Seek_WhilePaused_MovesPositionWithoutStartingPlayback()
    {
        var sources = new FakeSources(_ => FakePcmSource.Endless());
        await using var player = CreatePlayer(new FakeResolver(), sources);
        await player.PlayAsync(Video, CancellationToken.None);
        await player.PauseAsync(CancellationToken.None);

        var snapshot = await player.SeekToAsync(TimeSpan.FromHours(5), CancellationToken.None);

        Assert.False(snapshot.IsPlaying);
        Assert.Equal(TimeSpan.FromMinutes(3), snapshot.Position); // clamped to the duration
        Assert.Single(sources.Starts);
    }

    [Fact]
    public async Task Seek_OnLiveStream_IsIgnored()
    {
        var sources = new FakeSources(_ => FakePcmSource.Endless());
        await using var player = CreatePlayer(new FakeResolver { IsLive = true }, sources);
        await player.PlayAsync(Video, CancellationToken.None);

        await player.SeekToAsync(TimeSpan.FromSeconds(30), CancellationToken.None);

        Assert.Single(sources.Starts);
    }

    [Fact]
    public async Task TrackEnd_PublishesStoppedSnapshotAtDuration_AndResumeStartsOver()
    {
        var sources = new FakeSources(i =>
            i == 0 ? FakePcmSource.Finite(5) : FakePcmSource.Endless()
        );
        await using var player = CreatePlayer(new FakeResolver(), sources);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ended = WaitForEventAsync<PositionChanged>(
            player,
            e => !e.Snapshot.IsPlaying,
            cts.Token
        );

        await player.PlayAsync(Video, CancellationToken.None);
        var last = await ended;

        Assert.Equal(TimeSpan.FromMinutes(3), last.Snapshot.Position);

        await player.ResumeAsync(CancellationToken.None);
        Assert.Equal(TimeSpan.Zero, sources.Starts[1]);
    }

    [Fact]
    public async Task FailureBeforeAnyAudio_FailsThePlayCommand_WithoutRetrying()
    {
        var resolver = new FakeResolver();
        var sources = new FakeSources(_ =>
            FakePcmSource.Failing(0, "Server returned 403 Forbidden")
        );
        await using var player = CreatePlayer(resolver, sources);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            player.PlayAsync(Video, CancellationToken.None)
        );

        Assert.Contains("403", ex.Message);
        Assert.Equal(1, resolver.Calls);
    }

    [Fact]
    public async Task FailureMidTrack_ResolvesAFreshUrl_AndContinuesFromCurrentPosition()
    {
        var resolver = new FakeResolver();
        var sources = new FakeSources(i =>
            i == 0 ? FakePcmSource.Failing(10, "connection reset") : FakePcmSource.Endless()
        );
        await using var player = CreatePlayer(resolver, sources);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var failures = CountEvents<PlaybackFailed>(player, cts.Token);

        await player.PlayAsync(Video, CancellationToken.None);
        await WaitUntilAsync(() => sources.Starts.Count == 2);
        cts.Cancel();

        Assert.Equal(2, resolver.Calls);
        Assert.Equal(Frame * 10, sources.Starts[1]);
        Assert.Equal(0, await failures);
    }

    [Fact]
    public async Task RepeatedFailures_GiveUp_WithPlaybackFailedEvent()
    {
        var resolver = new FakeResolver();
        var sources = new FakeSources(_ => FakePcmSource.Failing(0, "gone"));
        sources.Override(0, FakePcmSource.Failing(3, "gone"));
        await using var player = CreatePlayer(resolver, sources);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var failed = WaitForEventAsync<PlaybackFailed>(player, _ => true, cts.Token);

        await player.PlayAsync(Video, CancellationToken.None);
        var ev = await failed;

        Assert.Equal("stream_failed", ev.Code);
        Assert.Equal("gone", ev.Message);
        Assert.Equal(3, resolver.Calls); // initial + two retries
    }

    [Fact]
    public async Task SetVolume_ClampsAndReports()
    {
        await using var player = CreatePlayer(
            new FakeResolver(),
            new FakeSources(_ => FakePcmSource.Endless())
        );
        await player.PlayAsync(Video, CancellationToken.None);

        Assert.Equal(0.25f, (await player.SetVolumeAsync(0.25f, CancellationToken.None)).Volume);
        Assert.Equal(1f, (await player.SetVolumeAsync(7f, CancellationToken.None)).Volume);
    }

    [Fact]
    public async Task Commands_WithoutATrack_Fail()
    {
        await using var player = CreatePlayer(
            new FakeResolver(),
            new FakeSources(_ => FakePcmSource.Endless())
        );
        await player.PlayAsync(Video, CancellationToken.None);
        await player.StopAsync(CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            player.PauseAsync(CancellationToken.None)
        );
    }

    [Fact]
    public async Task Dispose_KillsDecoder_AndEndsAudioStream()
    {
        var sources = new FakeSources(_ => FakePcmSource.Endless());
        var player = CreatePlayer(new FakeResolver(), sources);
        var packets = CountPackets(player, CancellationToken.None);
        await player.PlayAsync(Video, CancellationToken.None);
        await Task.Delay(100);

        await player.DisposeAsync();

        Assert.True(sources.Opened[0].Disposed);
        Assert.True((await packets.WaitAsync(TimeSpan.FromSeconds(5))) > 0);
    }

    [Fact]
    public void ApplyVolume_ScalesSamples()
    {
        short[] samples = [1000, -1000, short.MaxValue];

        StreamingMediaPlayer.ApplyVolume(samples, 0.5f);

        Assert.Equal([500, -500, short.MaxValue / 2], samples);
    }

    private static StreamingMediaPlayer CreatePlayer(FakeResolver resolver, FakeSources sources) =>
        new(
            resolver,
            sources,
            NullLogger<StreamingMediaPlayer>.Instance,
            startTimeout: TimeSpan.FromSeconds(5),
            shutdownTimeout: TimeSpan.FromSeconds(5)
        );

    private static Task<int> CountPackets(IMediaPlayer player, CancellationToken ct)
    {
        var stream = player.AudioPackets(ct).GetAsyncEnumerator(ct);
        return Task.Run(async () =>
        {
            var count = 0;
            try
            {
                while (await stream.MoveNextAsync())
                    count++;
            }
            catch (OperationCanceledException) { }
            return count;
        });
    }

    private static Task<int> CountEvents<T>(IMediaPlayer player, CancellationToken ct)
        where T : PlaybackEvent
    {
        var events = player.Events(ct).GetAsyncEnumerator(ct);
        return Task.Run(async () =>
        {
            var count = 0;
            try
            {
                while (await events.MoveNextAsync())
                {
                    if (events.Current is T)
                        count++;
                }
            }
            catch (OperationCanceledException) { }
            return count;
        });
    }

    private static Task<T> WaitForEventAsync<T>(
        IMediaPlayer player,
        Func<T, bool> match,
        CancellationToken ct
    )
        where T : PlaybackEvent
    {
        // Subscribe synchronously so no event published after this call is missed.
        var events = player.Events(ct).GetAsyncEnumerator(ct);
        var first = events.MoveNextAsync();
        return Task.Run(async () =>
        {
            var hasNext = await first;
            while (hasNext)
            {
                if (events.Current is T ev && match(ev))
                    return ev;
                hasNext = await events.MoveNextAsync();
            }
            throw new InvalidOperationException("Event stream ended.");
        });
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("Condition was not met in time.");
            await Task.Delay(10);
        }
    }

    private sealed class FakeResolver : IMediaResolver
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public bool IsLive { get; init; }

        public Task<ResolvedMedia> ResolveAsync(string videoId, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(
                new ResolvedMedia(
                    videoId,
                    "Title",
                    new Uri("https://media.example/stream"),
                    new Dictionary<string, string>(),
                    IsLive ? TimeSpan.Zero : TimeSpan.FromMinutes(3),
                    IsLive,
                    DateTimeOffset.UtcNow
                )
            );
        }
    }

    private sealed class FakeSources(Func<int, FakePcmSource> script) : IPcmSourceFactory
    {
        private readonly Dictionary<int, FakePcmSource> _overrides = new();
        private readonly List<FakePcmSource> _opened = new();
        private readonly List<TimeSpan> _starts = new();

        public IReadOnlyList<FakePcmSource> Opened
        {
            get
            {
                lock (_opened)
                    return _opened.ToList();
            }
        }

        public IReadOnlyList<TimeSpan> Starts
        {
            get
            {
                lock (_opened)
                    return _starts.ToList();
            }
        }

        public void Override(int index, FakePcmSource source) => _overrides[index] = source;

        public IPcmSource Open(ResolvedMedia media, TimeSpan start)
        {
            lock (_opened)
            {
                var index = _opened.Count;
                var source = _overrides.TryGetValue(index, out var o) ? o : script(index);
                _opened.Add(source);
                _starts.Add(start);
                return source;
            }
        }
    }

    /// <summary>
    /// Emits silent PCM frames: a fixed number and then a scripted exit, or
    /// forever until disposed (like a decoder that is killed).
    /// </summary>
    private sealed class FakePcmSource : IPcmSource
    {
        private readonly FrameStream _stream;
        private readonly PcmSourceExit _exit;

        private FakePcmSource(long? frames, PcmSourceExit exit)
        {
            _stream = new FrameStream(frames);
            _exit = exit;
        }

        public static FakePcmSource Endless() => new(null, new PcmSourceExit(false, "killed"));

        public static FakePcmSource Finite(long frames) =>
            new(frames, new PcmSourceExit(true, null));

        public static FakePcmSource Failing(long frames, string error) =>
            new(frames, new PcmSourceExit(false, error));

        public bool Disposed => _stream.Closed;
        public Stream Pcm => _stream;

        public Task<PcmSourceExit> WaitForExitAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(_exit);
        }

        public ValueTask DisposeAsync()
        {
            _stream.Closed = true;
            return ValueTask.CompletedTask;
        }

        private sealed class FrameStream(long? frames) : Stream
        {
            private long _remainingBytes =
                (frames ?? long.MaxValue / AudioFormat.PcmBytesPerFrame)
                * AudioFormat.PcmBytesPerFrame;

            public volatile bool Closed;

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (Closed || _remainingBytes <= 0)
                    return 0;
                var n = (int)Math.Min(count, _remainingBytes);
                Array.Clear(buffer, offset, n);
                _remainingBytes -= n;
                return n;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override void Flush() { }

            public override long Seek(long offset, SeekOrigin origin) =>
                throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) =>
                throw new NotSupportedException();
        }
    }
}
