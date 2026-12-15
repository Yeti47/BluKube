using BluKube.Server.Configuration;
using BluKube.Server.Core.Domain;
using BluKube.Server.Core.Playback;
using BluKube.Server.Core.Session;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BluKube.Server.Tests.Core.Session;

[Trait("Category", "Unit")]
public sealed class SessionManagerTests
{
    [Fact]
    public async Task CreateSession_GivesEachSessionItsOwnPlayer()
    {
        var factory = new FakePlayerFactory();
        await using var manager = CreateManager(factory);

        var a = await manager.CreateSessionAsync();
        var b = await manager.CreateSessionAsync();

        Assert.NotEqual(a.Id, b.Id);
        Assert.Equal(2, factory.Created.Count);
        Assert.NotSame(factory.Created[0], factory.Created[1]);
    }

    [Fact]
    public async Task CreateSession_RejectsBeyondCap_AndDisposesNothingExisting()
    {
        var factory = new FakePlayerFactory();
        await using var manager = CreateManager(
            factory,
            new SessionLimits
            {
                MaxSessions = 1,
                IdleTimeout = TimeSpan.FromHours(1),
                SweepInterval = TimeSpan.FromHours(1),
            }
        );

        await manager.CreateSessionAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.CreateSessionAsync());
        Assert.Single(await manager.ListSessionsAsync());
        Assert.False(factory.Created[0].Disposed);
    }

    [Fact]
    public async Task RemoveSession_DisposesItsPlayer()
    {
        var factory = new FakePlayerFactory();
        await using var manager = CreateManager(factory);
        var session = await manager.CreateSessionAsync();

        Assert.True(await manager.RemoveSessionAsync(session.Id));

        Assert.True(factory.Created[0].Disposed);
        Assert.Empty(await manager.ListSessionsAsync());
    }

    [Fact]
    public async Task Sweeper_KeepsReapingIdleSessions_WhenDisposeHangs()
    {
        var factory = new FakePlayerFactory { HangOnDispose = true };
        await using var manager = CreateManager(
            factory,
            new SessionLimits
            {
                MaxSessions = 4,
                IdleTimeout = TimeSpan.Zero,
                SweepInterval = TimeSpan.FromMilliseconds(20),
                DisposeTimeout = TimeSpan.FromMilliseconds(100),
            }
        );

        // Every dispose hangs. Before the fix, the first reap blocked the
        // sweeper forever and the rest stayed in the cap.
        for (var i = 0; i < 3; i++)
            await CreateIgnoringCapRaceAsync(manager);

        await WaitUntilAsync(async () => (await manager.ListSessionsAsync()).Count == 0);

        // The sweeper must still be alive for sessions created afterwards.
        await CreateIgnoringCapRaceAsync(manager);
        await WaitUntilAsync(async () => (await manager.ListSessionsAsync()).Count == 0);
        Assert.Equal(4, factory.Created.Count);
    }

    [Fact]
    public async Task RemoveSession_Returns_WhenDisposeHangs()
    {
        await using var manager = CreateManager(
            new FakePlayerFactory { HangOnDispose = true },
            new SessionLimits
            {
                MaxSessions = 4,
                IdleTimeout = TimeSpan.FromHours(1),
                SweepInterval = TimeSpan.FromHours(1),
                DisposeTimeout = TimeSpan.FromMilliseconds(100),
            }
        );

        var session = await manager.CreateSessionAsync();

        var removed = await manager
            .RemoveSessionAsync(session.Id)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(removed);
        Assert.Empty(await manager.ListSessionsAsync());
    }

    // With IdleTimeout zero the sweeper may reap a session while it is being
    // created; that doesn't matter for these tests.
    private static async Task CreateIgnoringCapRaceAsync(SessionManager manager)
    {
        try
        {
            await manager.CreateSessionAsync();
        }
        catch (InvalidOperationException) { }
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("Condition was not met in time.");
            await Task.Delay(20);
        }
    }

    private static SessionManager CreateManager(
        FakePlayerFactory factory,
        SessionLimits? limits = null
    ) =>
        new(
            factory,
            new FakeMediaPlayer(),
            Options.Create(
                limits
                    ?? new SessionLimits
                    {
                        MaxSessions = 4,
                        IdleTimeout = TimeSpan.FromHours(1),
                        SweepInterval = TimeSpan.FromHours(1),
                    }
            ),
            NullLogger<SessionManager>.Instance
        );

    private sealed class FakePlayerFactory : IMediaPlayerFactory
    {
        private readonly List<FakeMediaPlayer> _created = new();
        public bool HangOnDispose { get; init; }

        public IReadOnlyList<FakeMediaPlayer> Created
        {
            get
            {
                lock (_created)
                    return _created.ToList();
            }
        }

        public IMediaPlayer Create()
        {
            var player = new FakeMediaPlayer { HangOnDispose = HangOnDispose };
            lock (_created)
                _created.Add(player);
            return player;
        }
    }
}
