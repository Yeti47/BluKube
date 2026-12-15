using System.Text;
using System.Text.Json;
using BluKube.Server.Configuration;
using BluKube.Server.Core.Domain;
using BluKube.Server.Core.Engine.Processes;
using Microsoft.Extensions.Options;

namespace BluKube.Server.Core.Engine.YtDlp;

/// <summary>
/// YouTube search and stream resolution through the yt-dlp CLI. Each call
/// runs its own short-lived yt-dlp process; nothing is shared between calls.
/// </summary>
public sealed class YtDlpClient(
    IOptions<MediaEngineOptions> options,
    ILogger<YtDlpClient> logger,
    TimeProvider? time = null
) : IMediaSearch, IMediaResolver
{
    public const int MaxSearchResults = 100;

    // `%(.{a,b})j` prints just those fields as one JSON object per line, which
    // keeps the output small and the parsing trivial.
    private const string SearchFields = "%(.{id,title,channel,uploader,duration,live_status})j";
    private const string ResolveFields =
        "%(.{id,title,url,http_headers,duration,is_live,available_at})j";

    // yt-dlp's `available_at` has whole-second resolution.
    private static readonly TimeSpan AvailabilityMargin = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan MaxAvailabilityWait = TimeSpan.FromSeconds(30);

    private readonly MediaEngineOptions _options = options.Value;
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public async Task<IReadOnlyList<MediaItem>> SearchAsync(
        string query,
        int limit,
        CancellationToken ct
    )
    {
        var cleaned = CleanQuery(query);
        if (cleaned.Length == 0)
            return [];

        limit = Math.Clamp(limit, 1, MaxSearchResults);
        var stdout = await RunAsync(
            ["--flat-playlist", "--print", SearchFields, "--", $"ytsearch{limit}:{cleaned}"],
            ct
        );
        return ParseSearchResults(stdout);
    }

    public async Task<ResolvedMedia> ResolveAsync(string videoId, CancellationToken ct)
    {
        var url = VideoId.ToWatchUrl(videoId);
        var stdout = await RunAsync(
            ["--no-playlist", "--format", "bestaudio/best", "--print", ResolveFields, "--", url],
            ct
        );

        var (media, availableAt) = ParseResolved(stdout, videoId, _time.GetUtcNow());
        await WaitUntilAvailableAsync(availableAt, ct);
        return media;
    }

    private async Task WaitUntilAvailableAsync(DateTimeOffset? availableAt, CancellationToken ct)
    {
        if (availableAt is null)
            return;

        var wait = availableAt.Value + AvailabilityMargin - _time.GetUtcNow();
        if (wait <= TimeSpan.Zero)
            return;

        await Task.Delay(wait < MaxAvailabilityWait ? wait : MaxAvailabilityWait, _time, ct);
    }

    private async Task<string> RunAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        string? cookies = null;
        try
        {
            var fullArgs = new List<string> { "--ignore-config", "--no-warnings" };
            if (!string.IsNullOrWhiteSpace(_options.CookiesFile))
            {
                // yt-dlp writes the jar back when it exits. A private copy keeps
                // concurrent calls from clobbering each other and lets the
                // original stay read-only.
                cookies = Path.Combine(Path.GetTempPath(), $"blukube-cookies-{Guid.NewGuid():N}");
                File.Copy(_options.CookiesFile, cookies);
                fullArgs.AddRange(["--cookies", cookies]);
            }
            fullArgs.AddRange(_options.YtDlpExtraArguments);
            fullArgs.AddRange(args);

            var result = await ProcessRunner.RunAsync(
                _options.YtDlpPath,
                fullArgs,
                _options.CommandTimeout,
                ct
            );
            if (result.ExitCode != 0)
            {
                logger.LogWarning(
                    "yt-dlp exited with {ExitCode}: {Stderr}",
                    result.ExitCode,
                    result.Stderr.Trim()
                );
                throw new InvalidOperationException(DescribeError(result.Stderr));
            }
            return result.Stdout;
        }
        finally
        {
            if (cookies is not null)
            {
                try
                {
                    File.Delete(cookies);
                }
                catch { }
            }
        }
    }

    internal static IReadOnlyList<MediaItem> ParseSearchResults(string stdout)
    {
        var items = new List<MediaItem>();
        foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            JsonElement entry;
            try
            {
                entry = JsonDocument.Parse(line).RootElement;
            }
            catch (JsonException)
            {
                continue;
            }

            var id = GetString(entry, "id");
            if (!VideoId.IsValid(id))
                continue;

            var isLive = GetString(entry, "live_status") is "is_live" or "is_upcoming";
            items.Add(
                new MediaItem(
                    GetString(entry, "title") ?? "Unknown title",
                    GetString(entry, "channel")
                        ?? GetString(entry, "uploader")
                        ?? "Unknown channel",
                    VideoId.ToWatchUrl(id!),
                    isLive ? TimeSpan.Zero : GetSeconds(entry, "duration")
                )
            );
        }
        return items;
    }

    internal static (ResolvedMedia Media, DateTimeOffset? AvailableAt) ParseResolved(
        string stdout,
        string videoId,
        DateTimeOffset now
    )
    {
        var line = stdout
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(l => l.TrimStart().StartsWith('{'));
        if (line is null)
            throw new InvalidOperationException("yt-dlp returned no stream for this video.");

        var root = JsonDocument.Parse(line).RootElement;
        var url = GetString(root, "url");
        if (
            !Uri.TryCreate(url, UriKind.Absolute, out var streamUrl)
            || streamUrl.Scheme != Uri.UriSchemeHttps
        )
        {
            throw new InvalidOperationException("yt-dlp returned no usable stream URL.");
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("http_headers", out var h) && h.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in h.EnumerateObject())
            {
                if (p.Value.ValueKind == JsonValueKind.String)
                    headers[p.Name] = p.Value.GetString()!;
            }
        }

        DateTimeOffset? availableAt =
            root.TryGetProperty("available_at", out var at) && at.TryGetInt64(out var epoch)
                ? DateTimeOffset.FromUnixTimeSeconds(epoch)
                : null;

        var isLive =
            root.TryGetProperty("is_live", out var live) && live.ValueKind == JsonValueKind.True;

        return (
            new ResolvedMedia(
                videoId,
                GetString(root, "title") ?? videoId,
                streamUrl,
                headers,
                isLive ? TimeSpan.Zero : GetSeconds(root, "duration"),
                isLive,
                now
            ),
            availableAt
        );
    }

    /// <summary>
    /// Picks yt-dlp's <c>ERROR:</c> lines out of stderr, which carry the
    /// user-relevant reason ("Video unavailable", "Sign in to confirm…").
    /// </summary>
    internal static string DescribeError(string stderr)
    {
        var errors = stderr
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => l.StartsWith("ERROR:", StringComparison.Ordinal))
            .Select(l => l["ERROR:".Length..].Trim())
            .ToList();

        if (errors.Count > 0)
            return string.Join(" ", errors);

        var tail = stderr.Trim();
        return tail.Length == 0
            ? "yt-dlp failed without an error message."
            : tail[Math.Max(0, tail.Length - 300)..];
    }

    private static string CleanQuery(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return string.Empty;

        var sb = new StringBuilder(query.Length);
        foreach (var c in query)
            sb.Append(char.IsControl(c) ? ' ' : c);
        return sb.ToString().Trim();
    }

    private static string? GetString(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static TimeSpan GetSeconds(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v)
        && v.ValueKind == JsonValueKind.Number
        && v.TryGetDouble(out var s)
        && s > 0
            ? TimeSpan.FromSeconds(s)
            : TimeSpan.Zero;
}
