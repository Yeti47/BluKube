using System.Diagnostics;
using System.Globalization;
using System.Text;
using BluKube.Server.Configuration;
using BluKube.Server.Core.Domain;
using BluKube.Server.Core.Engine.Processes;
using Microsoft.Extensions.Options;

namespace BluKube.Server.Core.Engine.Audio;

public sealed class FfmpegPcmSourceFactory(
    IOptions<MediaEngineOptions> options,
    ILogger<FfmpegPcmSource> logger
) : IPcmSourceFactory
{
    public IPcmSource Open(ResolvedMedia media, TimeSpan start) =>
        FfmpegPcmSource.Start(options.Value, media, start, logger);
}

/// <summary>
/// One ffmpeg process reading the stream URL and writing PCM to stdout.
/// ffmpeg is never told to pace itself: the reader's speed throttles it
/// through the pipe, so pausing is just "stop reading and kill it".
/// </summary>
public sealed class FfmpegPcmSource : IPcmSource
{
    private const int MaxStderrChars = 4000;
    private const long InitialRequestSize = 256 * 1024;

    private readonly Process _proc;
    private readonly Task _stderrPump;
    private readonly StringBuilder _stderr = new();
    private int _disposed;

    public Stream Pcm => _proc.StandardOutput.BaseStream;

    private FfmpegPcmSource(Process proc, ILogger logger)
    {
        _proc = proc;
        // Drain stderr so ffmpeg never blocks on it, and keep the tail around
        // as the failure reason.
        _stderrPump = Task.Run(async () =>
        {
            try
            {
                string? line;
                while ((line = await proc.StandardError.ReadLineAsync()) is not null)
                {
                    logger.LogDebug("ffmpeg: {Line}", line);
                    lock (_stderr)
                    {
                        _stderr.AppendLine(line);
                        if (_stderr.Length > MaxStderrChars)
                            _stderr.Remove(0, _stderr.Length - MaxStderrChars);
                    }
                }
            }
            catch
            {
                // Process gone.
            }
        });
    }

    internal static FfmpegPcmSource Start(
        MediaEngineOptions options,
        ResolvedMedia media,
        TimeSpan start,
        ILogger logger
    )
    {
        var psi = new ProcessStartInfo(options.FfmpegPath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
        };
        foreach (var arg in BuildArguments(options, media, start))
            psi.ArgumentList.Add(arg);

        var proc = ProcessRunner.Start(psi);
        proc.StandardInput.Close();
        return new FfmpegPcmSource(proc, logger);
    }

    internal static IReadOnlyList<string> BuildArguments(
        MediaEngineOptions options,
        ResolvedMedia media,
        TimeSpan start
    )
    {
        var args = new List<string> { "-hide_banner", "-nostdin", "-loglevel", "error" };

        if (!media.IsLive && start > TimeSpan.Zero)
        {
            args.AddRange([
                "-ss",
                start.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture),
            ]);
        }

        // The URL comes from yt-dlp, but never let it reach local files or
        // exotic protocols (hls + crypto are needed for live streams), and
        // check certificates even on ffmpeg builds that don't by default.
        args.AddRange(["-protocol_whitelist", "https,tls,tcp,hls,crypto", "-tls_verify", "1"]);

        var headers = new StringBuilder();
        foreach (var (name, value) in media.HttpHeaders)
        {
            if (name.Equals("User-Agent", StringComparison.OrdinalIgnoreCase))
            {
                // YouTube rejects ffmpeg's own Lavf user agent.
                args.AddRange(["-user_agent", value]);
            }
            else if (!ContainsLineBreak(name) && !ContainsLineBreak(value))
            {
                headers.Append(name).Append(": ").Append(value).Append("\r\n");
            }
        }
        if (headers.Length > 0)
            args.AddRange(["-headers", headers.ToString()]);

        if (options.HttpRequestSize > 0)
        {
            args.AddRange([
                "-request_size",
                options.HttpRequestSize.ToString(CultureInfo.InvariantCulture),
                "-initial_request_size",
                Math.Min(options.HttpRequestSize, InitialRequestSize)
                    .ToString(CultureInfo.InvariantCulture),
            ]);
        }

        args.AddRange([
            "-reconnect",
            "1",
            "-reconnect_on_network_error",
            "1",
            "-reconnect_delay_max",
            "5",
            "-i",
            media.StreamUrl.AbsoluteUri,
            "-vn",
            "-sn",
            "-dn",
            "-ac",
            AudioFormat.Channels.ToString(CultureInfo.InvariantCulture),
            "-ar",
            AudioFormat.SampleRate.ToString(CultureInfo.InvariantCulture),
            "-f",
            "s16le",
            "pipe:1",
        ]);
        return args;
    }

    public async Task<PcmSourceExit> WaitForExitAsync(CancellationToken ct)
    {
        await _proc.WaitForExitAsync(ct);
        await _stderrPump.WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);

        if (_proc.ExitCode == 0)
            return new PcmSourceExit(true, null);

        string tail;
        lock (_stderr)
        {
            tail = _stderr.ToString().Trim();
        }
        return new PcmSourceExit(
            false,
            tail.Length > 0 ? LastLine(tail) : $"ffmpeg exited with code {_proc.ExitCode}."
        );
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
            return;

        ProcessRunner.Kill(_proc);
        try
        {
            await _proc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch { }
        _proc.Dispose();
    }

    private static bool ContainsLineBreak(string s) => s.AsSpan().IndexOfAny('\r', '\n') >= 0;

    // ffmpeg prints the useful reason last ("Server returned 403 Forbidden").
    private static string LastLine(string text)
    {
        var lines = text.Split(
            '\n',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
        );
        return lines.Length == 0 ? text : lines[^1];
    }
}
