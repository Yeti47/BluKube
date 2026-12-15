namespace BluKube.Server.Core.Session;

public interface ISessionManager
{
    Task<IMediaSession> CreateSessionAsync(CancellationToken cancellationToken = default);
    Task<IMediaSession?> GetSessionAsync(Guid sessionId);
    Task<bool> RemoveSessionAsync(Guid sessionId);
    Task<IReadOnlyList<IMediaSession>> ListSessionsAsync();
}
