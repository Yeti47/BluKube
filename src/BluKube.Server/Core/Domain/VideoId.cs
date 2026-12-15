using System.Text.RegularExpressions;

namespace BluKube.Server.Core.Domain;

/// <summary>
/// YouTube video id validation. Video ids arrive straight from clients and
/// are turned into a URL for yt-dlp, which will fetch almost any URL it is
/// given; only accepting the strict id shape keeps it pointed at YouTube.
/// </summary>
public static partial class VideoId
{
    public static bool IsValid(string? value) => value is not null && Pattern().IsMatch(value);

    public static void EnsureValid(string? value)
    {
        if (!IsValid(value))
        {
            throw new ArgumentException($"'{value}' is not a valid YouTube video id.");
        }
    }

    public static string ToWatchUrl(string videoId)
    {
        EnsureValid(videoId);
        return $"https://www.youtube.com/watch?v={videoId}";
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{11}$")]
    private static partial Regex Pattern();
}
