namespace BluKube.Server.Configuration;

/// <summary>
/// External tools used for search and playback: yt-dlp finds and resolves
/// streams, ffmpeg decodes them.
/// </summary>
public sealed class MediaEngineOptions
{
    public const string SectionName = "Engine";

    /// <summary>yt-dlp executable (name on <c>PATH</c> or absolute path).</summary>
    public string YtDlpPath { get; set; } = "yt-dlp";

    /// <summary>ffmpeg executable (name on <c>PATH</c> or absolute path).</summary>
    public string FfmpegPath { get; set; } = "ffmpeg";

    /// <summary>
    /// Optional Netscape-format cookies file handed to yt-dlp, for servers
    /// whose IP YouTube asks to "confirm you're not a bot". The file is
    /// copied per call, so it can be mounted read-only.
    /// </summary>
    public string? CookiesFile { get; set; }

    /// <summary>Extra arguments appended to every yt-dlp invocation.</summary>
    public string[] YtDlpExtraArguments { get; set; } = [];

    /// <summary>Upper bound for a single yt-dlp search or resolve call.</summary>
    public TimeSpan CommandTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Size of each HTTP range request ffmpeg makes against the stream.
    /// YouTube throttles open-ended range requests to roughly playback speed,
    /// which makes seeking crawl; bounded requests are served at full speed.
    /// Needs ffmpeg 8.1 or newer. Set to 0 for older ffmpeg builds (seeking
    /// then becomes slow on long videos).
    /// </summary>
    public long HttpRequestSize { get; set; } = 1024 * 1024;
}
