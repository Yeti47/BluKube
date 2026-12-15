using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using BluKube.Server.Core.Domain;
using BluKube.Server.Core.Engine.Audio;

namespace BluKube.Server.Core.Playback;

/// <summary>
/// Plays one track at a time by decoding it to PCM, applying volume, encoding
/// Opus frames and releasing them at playback speed. Pause and seek restart
/// the decoder at the wanted position; nothing is buffered beyond a few
/// frames, so commands take effect immediately.
/// </summary>
public sealed class StreamingMediaPlayer : IMediaPlayer
{
    private static readonly TimeSpan FrameDuration = TimeSpan.FromMilliseconds(
        AudioFormat.FrameMilliseconds
    );

    // Position ticks every 500 ms, the cadence clients are used to.
    private const int FramesPerTick = 500 / AudioFormat.FrameMilliseconds;

    // How far frames may run ahead of the wall clock. Absorbs network jitter,
    // but must stay well below the clients' ~120 ms playback buffer, which
    // drops whatever doesn't fit.
    private const int LeadFrames = 3;

    // Mid-track stream failures (expired URL, refused request) are retried
    // with a freshly resolved URL from the current position.
    private const int MaxRetries = 2;

    // A URL this young that fails before any audio won't do better on retry.
    private static readonly TimeSpan FreshMediaAge = TimeSpan.FromMinutes(1);

    private readonly IMediaResolver _resolver;
    private readonly IPcmSourceFactory _sources;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly TimeSpan _startTimeout;
    private readonly TimeSpan _shutdownTimeout;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly ConcurrentDictionary<Guid, Channel<PlaybackEvent>> _subscribers = new();
    private readonly AudioBroadcast _audio = new();
    private readonly object _stateLock = new();

    // Guarded by _stateLock.
    private ResolvedMedia? _media;
    private TimeSpan _segmentStart; // where the running (or last) decode started
    private long _segmentFrames; // frames released since then
    private bool _playing;
    private bool _ended;

    private float _volume = 1f;

    // Guarded by _gate.
    private CancellationTokenSource? _pipelineCts;
    private Task? _pipelineTask;

    private int _disposed;

    public StreamingMediaPlayer(
        IMediaResolver resolver,
        IPcmSourceFactory sources,
        ILogger<StreamingMediaPlayer> logger,
        TimeProvider? time = null,
        TimeSpan? startTimeout = null,
        TimeSpan? shutdownTimeout = null
    )
    {
        _resolver = resolver;
        _sources = sources;
        _logger = logger;
        _time = time ?? TimeProvider.System;
        _startTimeout = startTimeout ?? TimeSpan.FromSeconds(30);
        _shutdownTimeout = shutdownTimeout ?? TimeSpan.FromSeconds(10);
    }

    // --- Commands --------------------------------------------------------

    public async Task<PlayerSnapshot> PlayAsync(string videoId, CancellationToken ct)
    {
        VideoId.EnsureValid(videoId);

        await _gate.WaitAsync(ct);
        try
        {
            ThrowIfDisposed();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                ct,
                _disposeCts.Token
            );

            // The old track stops now, even if the new one fails to resolve.
            await StopPipelineAsync();
            SetMedia(null);

            var media = await _resolver.ResolveAsync(videoId, linked.Token);
            SetMedia(media);
            await StartPipelineAsync(media, TimeSpan.Zero, linked.Token);
            return Snapshot();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            ThrowIfDisposed();
            await StopPipelineAsync();
            SetMedia(null);
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<PlayerSnapshot> PauseAsync(CancellationToken ct) =>
        OnMedia(
            async (_, _) =>
            {
                await StopPipelineAsync();
                lock (_stateLock)
                {
                    _segmentStart = PositionLocked();
                    _segmentFrames = 0;
                    _playing = false;
                }
                return Snapshot();
            },
            ct
        );

    public Task<PlayerSnapshot> ResumeAsync(CancellationToken ct) =>
        OnMedia(
            async (media, linkedCt) =>
            {
                if (_pipelineTask is { IsCompleted: false })
                    return Snapshot();

                TimeSpan from;
                lock (_stateLock)
                {
                    // Like a media element: playing an ended track starts over.
                    from = _ended ? TimeSpan.Zero : PositionLocked();
                }
                await StartPipelineAsync(media, from, linkedCt);
                return Snapshot();
            },
            ct
        );

    public Task<PlayerSnapshot> SeekToAsync(TimeSpan position, CancellationToken ct) =>
        OnMedia(
            async (media, linkedCt) =>
            {
                if (media.IsLive)
                    return Snapshot();

                var target = position < TimeSpan.Zero ? TimeSpan.Zero : position;
                if (media.Duration > TimeSpan.Zero && target > media.Duration)
                    target = media.Duration;

                var wasPlaying = _pipelineTask is { IsCompleted: false };
                await StopPipelineAsync();
                lock (_stateLock)
                {
                    _segmentStart = target;
                    _segmentFrames = 0;
                    _playing = false;
                    _ended = false;
                }

                if (wasPlaying)
                    await StartPipelineAsync(media, target, linkedCt);
                return Snapshot();
            },
            ct
        );

    public Task<PlayerSnapshot> SetVolumeAsync(float volume, CancellationToken ct) =>
        OnMedia(
            (_, _) =>
            {
                // Applied to the next frame; no need to touch the decoder.
                Volatile.Write(ref _volume, Math.Clamp(volume, 0f, 1f));
                return Task.FromResult(Snapshot());
            },
            ct
        );

    // --- Streams -----------------------------------------------------------

    public async IAsyncEnumerable<PlaybackEvent> Events(
        [EnumeratorCancellation] CancellationToken ct
    )
    {
        var channel = Channel.CreateUnbounded<PlaybackEvent>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = false }
        );
        var key = Guid.NewGuid();
        _subscribers[key] = channel;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        try
        {
            await foreach (var ev in channel.Reader.ReadAllAsync(linked.Token))
            {
                yield return ev;
            }
        }
        finally
        {
            _subscribers.TryRemove(key, out _);
        }
    }

    public IAsyncEnumerable<byte[]> AudioPackets(CancellationToken ct) => _audio.Subscribe(ct);

    // --- Pipeline ----------------------------------------------------------

    /// <summary>
    /// Starts decoding at <paramref name="position"/> and returns once the
    /// first frame is out, so a command only reports "playing" when audio is
    /// actually flowing and a broken stream surfaces as the command's error.
    /// </summary>
    private async Task StartPipelineAsync(
        ResolvedMedia media,
        TimeSpan position,
        CancellationToken ct
    )
    {
        await StopPipelineAsync();
        lock (_stateLock)
        {
            _segmentStart = position;
            _segmentFrames = 0;
            _ended = false;
        }

        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
        _pipelineCts = cts;
        _pipelineTask = Task.Run(() => RunPipelineAsync(media, position, ready, cts.Token));

        try
        {
            await ready.Task.WaitAsync(_startTimeout, _time, ct);
        }
        catch (TimeoutException)
        {
            await StopPipelineAsync();
            throw new TimeoutException(
                $"The audio stream did not start within {_startTimeout.TotalSeconds:0}s."
            );
        }
        catch
        {
            await StopPipelineAsync();
            throw;
        }
    }

    private async Task StopPipelineAsync()
    {
        var cts = _pipelineCts;
        var task = _pipelineTask;
        _pipelineCts = null;
        _pipelineTask = null;
        if (cts is null)
            return;

        try
        {
            cts.Cancel();
        }
        catch { }

        if (task is not null)
        {
            try
            {
                await task.WaitAsync(_shutdownTimeout);
            }
            catch { }
        }

        // A pipeline that outlived the timeout may still observe its token.
        if (task is null || task.IsCompleted)
            cts.Dispose();
    }

    private async Task RunPipelineAsync(
        ResolvedMedia media,
        TimeSpan position,
        TaskCompletionSource ready,
        CancellationToken ct
    )
    {
        var failures = 0;
        try
        {
            while (true)
            {
                long frames;
                PcmSourceExit exit;
                var source = _sources.Open(media, position);
                await using (source)
                {
                    // Reads from a decoder stuck on the network don't observe
                    // the token; killing the decoder ends them.
                    await using var stop = ct.Register(() => _ = source.DisposeAsync().AsTask());
                    frames = await PumpAsync(source.Pcm, ready, ct);
                    exit = await source.WaitForExitAsync(ct);
                }

                if (exit.Completed)
                {
                    OnTrackEnded(media);
                    ready.TrySetResult();
                    return;
                }

                var error = exit.Error ?? "The audio stream failed.";
                if (frames > 0)
                    failures = 0;

                var mayRetry =
                    ++failures <= MaxRetries
                    && (
                        ready.Task.IsCompleted
                        || _time.GetUtcNow() - media.ResolvedAt > FreshMediaAge
                    );
                if (!mayRetry)
                {
                    Fail(ready, error);
                    return;
                }

                _logger.LogInformation(
                    "Audio stream for {VideoId} failed ({Error}); resuming with a fresh URL",
                    media.VideoId,
                    error
                );
                media = await _resolver.ResolveAsync(media.VideoId, ct);
                lock (_stateLock)
                {
                    position = PositionLocked();
                    _media = media;
                    _segmentStart = position;
                    _segmentFrames = 0;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            ready.TrySetCanceled(ct);
        }
        catch (Exception ex)
        {
            Fail(ready, ex.Message);
        }
    }

    /// <summary>
    /// Moves PCM from the decoder to listeners at playback speed. Returns the
    /// number of frames released once the decoder's output ends.
    /// </summary>
    private async Task<long> PumpAsync(Stream pcm, TaskCompletionSource ready, CancellationToken ct)
    {
        using var encoder = new OpusEncoder();
        var bytes = new byte[AudioFormat.PcmBytesPerFrame];
        var samples = new short[AudioFormat.SamplesPerFrame * AudioFormat.Channels];
        var clockStart = _time.GetTimestamp();
        long frames = 0;

        while (true)
        {
            var read = await ReadFrameAsync(pcm, bytes, ct);
            if (read == 0)
                return frames;
            if (read < bytes.Length)
                bytes.AsSpan(read).Clear();

            Buffer.BlockCopy(bytes, 0, samples, 0, bytes.Length);
            ApplyVolume(samples, Volatile.Read(ref _volume));
            try
            {
                _audio.Publish(encoder.Encode(samples));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Opus encode failed; skipping frame");
            }

            frames++;
            bool tick;
            lock (_stateLock)
            {
                _segmentFrames++;
                _playing = true;
                tick = _segmentFrames % FramesPerTick == 0;
            }
            if (frames == 1)
                ready.TrySetResult();
            if (tick)
                Publish(new PositionChanged(Snapshot()));

            if (read < bytes.Length)
                return frames;

            var wait = FrameDuration * (frames - LeadFrames) - _time.GetElapsedTime(clockStart);
            if (wait > TimeSpan.Zero)
                await Task.Delay(wait, _time, ct);
        }
    }

    private static async ValueTask<int> ReadFrameAsync(
        Stream stream,
        byte[] buffer,
        CancellationToken ct
    )
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(total), ct);
            if (n == 0)
                break;
            total += n;
        }
        return total;
    }

    internal static void ApplyVolume(Span<short> samples, float volume)
    {
        if (volume >= 0.999f)
            return;
        for (var i = 0; i < samples.Length; i++)
            samples[i] = (short)(samples[i] * volume);
    }

    private void OnTrackEnded(ResolvedMedia media)
    {
        lock (_stateLock)
        {
            if (media.Duration > TimeSpan.Zero)
            {
                _segmentStart = media.Duration;
                _segmentFrames = 0;
            }
            _playing = false;
            _ended = true;
        }
        _logger.LogInformation("Track {VideoId} ended", media.VideoId);
        Publish(new PositionChanged(Snapshot()));
    }

    /// <summary>
    /// Before the first frame the failure belongs to the command that started
    /// the stream; after it, nobody is waiting, so it becomes an event.
    /// </summary>
    private void Fail(TaskCompletionSource ready, string message)
    {
        lock (_stateLock)
        {
            _playing = false;
        }
        if (!ready.TrySetException(new InvalidOperationException(message)))
        {
            _logger.LogWarning("Audio stream failed: {Error}", message);
            Publish(new PlaybackFailed("stream_failed", message));
        }
    }

    // --- State -------------------------------------------------------------

    private void SetMedia(ResolvedMedia? media)
    {
        lock (_stateLock)
        {
            _media = media;
            _segmentStart = TimeSpan.Zero;
            _segmentFrames = 0;
            _playing = false;
            _ended = false;
        }
    }

    private PlayerSnapshot Snapshot()
    {
        lock (_stateLock)
        {
            return new PlayerSnapshot(
                _media?.VideoId ?? string.Empty,
                PositionLocked(),
                _media?.Duration ?? TimeSpan.Zero,
                _playing,
                Volatile.Read(ref _volume)
            );
        }
    }

    private TimeSpan PositionLocked()
    {
        var position = _segmentStart + FrameDuration * _segmentFrames;
        return _media is { Duration: var d } && d > TimeSpan.Zero && position > d ? d : position;
    }

    private async Task<PlayerSnapshot> OnMedia(
        Func<ResolvedMedia, CancellationToken, Task<PlayerSnapshot>> action,
        CancellationToken ct
    )
    {
        await _gate.WaitAsync(ct);
        try
        {
            ThrowIfDisposed();
            ResolvedMedia media;
            lock (_stateLock)
            {
                media = _media ?? throw new InvalidOperationException("No active playback.");
            }
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                ct,
                _disposeCts.Token
            );
            return await action(media, linked.Token);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void Publish(PlaybackEvent ev)
    {
        foreach (var sub in _subscribers.Values)
        {
            sub.Writer.TryWrite(ev);
        }
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) == 1)
        {
            throw new ObjectDisposedException(nameof(StreamingMediaPlayer));
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
            return;

        // Cancels in-flight commands, resolves and the running pipeline (its
        // token is linked), which kills the decoder.
        try
        {
            _disposeCts.Cancel();
        }
        catch { }

        foreach (var sub in _subscribers.Values)
        {
            sub.Writer.TryComplete();
        }
        _subscribers.Clear();
        _audio.Complete();

        var gateHeld = await _gate.WaitAsync(_shutdownTimeout);
        try
        {
            if (gateHeld)
                await StopPipelineAsync();
        }
        finally
        {
            if (gateHeld)
            {
                _gate.Release();
                _gate.Dispose();
                _disposeCts.Dispose();
            }
        }
    }
}
