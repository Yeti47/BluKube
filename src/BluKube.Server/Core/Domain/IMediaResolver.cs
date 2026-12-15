namespace BluKube.Server.Core.Domain;

/// <summary>
/// Turns a video id into a directly readable audio stream.
/// </summary>
public interface IMediaResolver
{
    /// <summary>
    /// Resolves <paramref name="videoId"/> to a stream URL. Only returns once
    /// the URL is actually usable; YouTube hands out URLs a few seconds
    /// before it starts serving them.
    /// </summary>
    Task<ResolvedMedia> ResolveAsync(string videoId, CancellationToken ct);
}

/// <param name="VideoId">The YouTube video id this stream belongs to.</param>
/// <param name="StreamUrl">Direct URL of the selected audio stream.</param>
/// <param name="HttpHeaders">Headers that must accompany requests to <paramref name="StreamUrl"/>.</param>
/// <param name="Duration">Track length; <see cref="TimeSpan.Zero"/> when unknown (live).</param>
/// <param name="IsLive">Live streams can't be seeked and have no fixed end.</param>
/// <param name="ResolvedAt">When the URL was obtained; stream URLs expire after a few hours.</param>
public sealed record ResolvedMedia(
    string VideoId,
    string Title,
    Uri StreamUrl,
    IReadOnlyDictionary<string, string> HttpHeaders,
    TimeSpan Duration,
    bool IsLive,
    DateTimeOffset ResolvedAt
);
