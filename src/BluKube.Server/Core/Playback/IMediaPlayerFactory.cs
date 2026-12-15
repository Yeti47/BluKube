using BluKube.Server.Core.Domain;
using BluKube.Server.Core.Engine.Audio;

namespace BluKube.Server.Core.Playback;

/// <summary>Creates one independent player per session.</summary>
public interface IMediaPlayerFactory
{
    IMediaPlayer Create();
}

public sealed class StreamingMediaPlayerFactory(
    IMediaResolver resolver,
    IPcmSourceFactory pcmSources,
    ILoggerFactory loggers
) : IMediaPlayerFactory
{
    public IMediaPlayer Create() =>
        new StreamingMediaPlayer(
            resolver,
            pcmSources,
            loggers.CreateLogger<StreamingMediaPlayer>()
        );
}
