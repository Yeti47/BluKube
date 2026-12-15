using BluKube.Server.Core.Domain;

namespace BluKube.Server.Core.Engine.Audio;

/// <summary>
/// Opens decoders for resolved media. Each call starts an independent decode
/// at the given position; seeking means opening a new source.
/// </summary>
public interface IPcmSourceFactory
{
    IPcmSource Open(ResolvedMedia media, TimeSpan start);
}

/// <summary>
/// A running decode of one stream into raw interleaved s16le PCM in
/// <see cref="AudioFormat"/> (48 kHz stereo). Disposing stops the decode.
/// </summary>
public interface IPcmSource : IAsyncDisposable
{
    /// <summary>Decoded PCM. Ends when the track ends or the decoder fails.</summary>
    Stream Pcm { get; }

    /// <summary>
    /// Waits for the decoder to finish after <see cref="Pcm"/> ended, and
    /// reports whether it reached the end of the track or failed.
    /// </summary>
    Task<PcmSourceExit> WaitForExitAsync(CancellationToken ct);
}

/// <param name="Completed">True when the whole stream was decoded.</param>
/// <param name="Error">Decoder's explanation when <paramref name="Completed"/> is false.</param>
public sealed record PcmSourceExit(bool Completed, string? Error);
