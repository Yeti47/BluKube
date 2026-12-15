using System.Collections.Concurrent;
using BluKube.Server.Configuration;
using BluKube.Server.Core.Domain;
using BluKube.Server.Core.Playback;
using Microsoft.Extensions.Options;

namespace BluKube.Server.Core.Session;

public sealed class SessionManager : ISessionManager, IAsyncDisposable
{
    private readonly IMediaPlayerFactory _playerFactory;
    private readonly IMediaSearch _search;
    private readonly ILogger<SessionManager> _logger;
    private readonly TimeProvider _clock;
    private readonly SessionLimits _options;
    private readonly ConcurrentDictionary<Guid, MediaSession> _sessions = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Task _sweeper;

    public SessionManager(
        IMediaPlayerFactory playerFactory,
        IMediaSearch search,
        IOptions<SessionLimits> options,
        ILogger<SessionManager> logger,
        TimeProvider? clock = null
    )
    {
        _playerFactory = playerFactory;
        _search = search;
        _options = options.Value;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
        _sweeper = Task.Run(SweepLoopAsync);
    }

    public async Task<IMediaSession> CreateSessionAsync(
        CancellationToken cancellationToken = default
    )
    {
        if (_sessions.Count >= _options.MaxSessions)
        {
            throw new InvalidOperationException(
                $"Session cap reached ({_options.MaxSessions}). Close an existing session and retry."
            );
        }

        // Players are cheap to create: no process runs until something plays.
        var session = new MediaSession(_playerFactory.Create(), _search);

        if (!_sessions.TryAdd(session.Id, session))
        {
            await session.DisposeAsync();
            throw new InvalidOperationException("Failed to add session to manager");
        }

        // Re-check cap under contention; if we slipped over, drop this one.
        if (_sessions.Count > _options.MaxSessions)
        {
            _sessions.TryRemove(session.Id, out _);
            await session.DisposeAsync();
            throw new InvalidOperationException(
                $"Session cap reached ({_options.MaxSessions}). Close an existing session and retry."
            );
        }

        return session;
    }

    public Task<IMediaSession?> GetSessionAsync(Guid sessionId)
    {
        _sessions.TryGetValue(sessionId, out var session);
        return Task.FromResult<IMediaSession?>(session);
    }

    public async Task<bool> RemoveSessionAsync(Guid sessionId)
    {
        if (_sessions.TryRemove(sessionId, out var session))
        {
            await DisposeBoundedAsync(session);
            return true;
        }
        return false;
    }

    // A wedged player must never block the caller (the idle sweeper or a hub
    // call) indefinitely: one hung dispose used to stop the sweeper for good,
    // so idle sessions piled up until the cap rejected every new client.
    private async Task DisposeBoundedAsync(IMediaSession session)
    {
        var dispose = session.DisposeAsync().AsTask();
        try
        {
            await dispose.WaitAsync(_options.DisposeTimeout, _clock);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning(
                "Disposing session {SessionId} did not finish within {Timeout}; no longer waiting for it",
                session.Id,
                _options.DisposeTimeout
            );
            _ = dispose.ContinueWith(
                t =>
                    _logger.LogWarning(
                        t.Exception,
                        "Late dispose of session {SessionId} failed",
                        session.Id
                    ),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default
            );
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to dispose session {SessionId}", session.Id);
        }
    }

    public Task<IReadOnlyList<IMediaSession>> ListSessionsAsync()
    {
        return Task.FromResult<IReadOnlyList<IMediaSession>>(
            _sessions.Values.Cast<IMediaSession>().ToList()
        );
    }

    private async Task SweepLoopAsync()
    {
        var ct = _disposeCts.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(_options.SweepInterval, _clock, ct);
                try
                {
                    await SweepOnceAsync();
                }
                catch (Exception ex)
                {
                    // Keep sweeping: a dead sweeper silently fills the session cap.
                    _logger.LogError(ex, "Idle session sweep failed");
                }
            }
        }
        catch (OperationCanceledException)
        { /* dispose */
        }
    }

    private async Task SweepOnceAsync()
    {
        var cutoff = _clock.GetUtcNow() - _options.IdleTimeout;
        var reaped = new List<IMediaSession>();
        foreach (var (id, session) in _sessions)
        {
            if (session.LastActivityAt > cutoff)
                continue;

            if (_sessions.TryRemove(id, out var removed))
            {
                _logger.LogInformation(
                    "Reaping idle session {SessionId} (last activity {LastActivity:o})",
                    id,
                    removed.LastActivityAt
                );
                reaped.Add(removed);
            }
        }

        await Task.WhenAll(reaped.Select(DisposeBoundedAsync));
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            _disposeCts.Cancel();
        }
        catch { }
        try
        {
            await _sweeper;
        }
        catch { }

        var sessions = _sessions.Values.ToList();
        _sessions.Clear();

        await Task.WhenAll(sessions.Select(DisposeBoundedAsync));

        _disposeCts.Dispose();
    }
}
