using System.Collections.Concurrent;
using BluKube.Server.Core.Session;

namespace BluKube.Server.Tests.Endpoints;

/// <summary>
/// Lightweight in-memory <see cref="ISessionManager"/> for REST tests:
/// no real players, just a dictionary of <see cref="FakeMediaSession"/>.
/// </summary>
internal sealed class FakeSessionManager : ISessionManager
{
    private readonly ConcurrentDictionary<Guid, FakeMediaSession> _sessions = new();
    public int MaxSessions { get; set; } = 4;

    public Task<IMediaSession> CreateSessionAsync(CancellationToken cancellationToken = default)
    {
        if (_sessions.Count >= MaxSessions)
        {
            throw new InvalidOperationException("Session cap reached.");
        }
        var s = new FakeMediaSession();
        _sessions[s.Id] = s;
        return Task.FromResult<IMediaSession>(s);
    }

    public Task<IMediaSession?> GetSessionAsync(Guid sessionId) =>
        Task.FromResult<IMediaSession?>(_sessions.TryGetValue(sessionId, out var s) ? s : null);

    public Task<bool> RemoveSessionAsync(Guid sessionId) =>
        Task.FromResult(_sessions.TryRemove(sessionId, out _));

    public Task<IReadOnlyList<IMediaSession>> ListSessionsAsync() =>
        Task.FromResult<IReadOnlyList<IMediaSession>>(
            _sessions.Values.Cast<IMediaSession>().ToList()
        );
}

internal sealed class FakeMediaSession : IMediaSession
{
    public Guid Id { get; } = Guid.NewGuid();
    public SessionState Current { get; private set; } = new IdleState();
    public DateTimeOffset LastActivityAt { get; } = DateTimeOffset.UtcNow;

    public Task<SessionState> SearchAsync(
        string query,
        int limit,
        CancellationToken ct = default
    ) => Task.FromResult(Current);

    public Task<SessionState> PlayAsync(string videoId, CancellationToken ct = default) =>
        Task.FromResult(Current);

    public Task<SessionState> StopAsync(CancellationToken ct = default) => Task.FromResult(Current);

    public Task<SessionState> PauseAsync(CancellationToken ct = default) =>
        Task.FromResult(Current);

    public Task<SessionState> ResumeAsync(CancellationToken ct = default) =>
        Task.FromResult(Current);

    public Task<SessionState> SeekToAsync(TimeSpan position, CancellationToken ct = default) =>
        Task.FromResult(Current);

    public Task<SessionState> SetVolumeAsync(float volume, CancellationToken ct = default) =>
        Task.FromResult(Current);

    public async IAsyncEnumerable<SessionState> States(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default
    )
    {
        yield return Current;
        await Task.CompletedTask;
    }

    public IAsyncEnumerable<byte[]> AudioFrames(CancellationToken ct = default) =>
        throw new InvalidOperationException("Audio not configured for endpoint test fake.");

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
