namespace BluKube.Server.Tests;

/// <summary>
/// Runs only where yt-dlp and ffmpeg are installed (e.g. the server image).
/// These tests talk to YouTube, so they also need network access.
/// </summary>
public sealed class ExternalToolsFactAttribute : FactAttribute
{
    public static string YtDlp =>
        Environment.GetEnvironmentVariable("BLUKUBE_TEST_YTDLP") ?? "yt-dlp";
    public static string Ffmpeg =>
        Environment.GetEnvironmentVariable("BLUKUBE_TEST_FFMPEG") ?? "ffmpeg";

    public override string Skip
    {
        get
        {
            var missing = new[] { YtDlp, Ffmpeg }.Where(t => !IsAvailable(t)).ToList();
            return missing.Count == 0
                ? null!
                : $"Requires {string.Join(" and ", missing)} on PATH (and network access).";
        }
    }

    private static bool IsAvailable(string tool)
    {
        if (Path.IsPathRooted(tool))
            return File.Exists(tool);

        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        return path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(dir => File.Exists(Path.Combine(dir, tool)));
    }
}
