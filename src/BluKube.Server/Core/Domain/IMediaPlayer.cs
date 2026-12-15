namespace BluKube.Server.Core.Domain;

/// <summary>
/// A single playback engine. Owns whatever resources are needed to play
/// one stream at a time. Commands return the resulting <see cref="PlayerSnapshot"/>;
/// background changes (position ticks, track end, failures) flow through
/// <see cref="Events"/>, and the encoded audio flows through <see cref="AudioPackets"/>.
/// </summary>
public interface IMediaPlayer : IAsyncDisposable
{
    Task<PlayerSnapshot> PlayAsync(string videoId, CancellationToken ct);
    Task StopAsync(CancellationToken ct);
    Task<PlayerSnapshot> PauseAsync(CancellationToken ct);
    Task<PlayerSnapshot> ResumeAsync(CancellationToken ct);
    Task<PlayerSnapshot> SeekToAsync(TimeSpan position, CancellationToken ct);
    Task<PlayerSnapshot> SetVolumeAsync(float volume, CancellationToken ct);

    IAsyncEnumerable<PlaybackEvent> Events(CancellationToken ct);

    /// <summary>
    /// Real-time paced Opus packets for whatever is currently playing. Each
    /// packet decodes to <see cref="AudioFormat.SamplesPerFrame"/> samples per
    /// channel. The stream stays open across tracks and simply goes quiet
    /// while nothing is playing. Multiple subscribers each get every packet.
    /// </summary>
    IAsyncEnumerable<byte[]> AudioPackets(CancellationToken ct);
}

public sealed record PlayerSnapshot(
    string VideoId,
    TimeSpan Position,
    TimeSpan Duration,
    bool IsPlaying,
    float Volume
);
