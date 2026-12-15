# BluKube Server — Clean Design

A focused design for the server side of BluKube. Goals:

- Small, single-purpose components.
- Clear seams for unit tests (no processes or network in the domain and session layers) and integration tests against real YouTube with the real tools.
- Stateful, session-oriented: the TUI is a dumb renderer; the server owns truth.
- **Per-session player isolation**: each session owns its own player and decoder. Multiple concurrent users never share playback state.
- Lean engine: YouTube access is delegated to `yt-dlp`, decoding to `ffmpeg`. The server keeps no browser, display server or sound server around.
- No language-preview ceremony (no `union`, no `static abstract` page factories).

---

## 1. Layered architecture

Four concentric layers. Lower layers know nothing about higher ones. Each layer has exactly one reason to change.

```mermaid
flowchart TB
    subgraph L4["L4 · Transport"]
        Hub["SessionHub<br/>(SignalR, typed methods)"]
        Rest["/v1 REST<br/>(thin one-shots)"]
    end
    subgraph L3["L3 · Session orchestration"]
        SM["ISessionManager<br/>(registry, cap, idle timeout)"]
        Sess["IMediaSession<br/>(per-client state machine,<br/>snapshot fan-out)"]
    end
    subgraph L2["L2 · Domain capabilities"]
        Search["IMediaSearch"]
        Player["IMediaPlayer<br/>(Play/Pause/Seek/Volume/Stop,<br/>events, audio packets)"]
        Resolver["IMediaResolver"]
    end
    subgraph L1["L1 · Engine (tools)"]
        YtDlp["YtDlpClient<br/>(yt-dlp CLI)"]
        Pcm["IPcmSourceFactory<br/>(ffmpeg CLI)"]
        Opus["OpusEncoder"]
    end

    Hub --> SM
    Hub --> Sess
    Rest --> SM
    Sess --> Search
    Sess --> Player
    Player --> Resolver
    Player --> Pcm
    Player --> Opus
    Search --> YtDlp
    Resolver --> YtDlp
```

### What each layer owns

| Layer        | Owns                                                                                 | Knows about   |
| ------------ | ------------------------------------------------------------------------------------ | ------------- |
| L1 Engine    | Process invocation, yt-dlp output parsing, ffmpeg arguments, Opus encoding           | Nothing above |
| L2 Domain    | Verbs (`PlayAsync`, `SearchAsync`), playback pacing, position tracking, retry policy | L1 seams      |
| L3 Session   | Session identity, lifecycle, snapshot fan-out, audio stream access, idle timeout     | L2            |
| L4 Transport | SignalR contract, auth, REST endpoints                                               | L3            |

The **testable seams** are `IMediaResolver` and `IPcmSourceFactory` underneath the player, and `IMediaPlayer` / `IMediaSearch` above it. The player is unit-tested against a fake resolver and scripted PCM sources; hub and session logic test against fakes implementing `IMediaPlayer` / `IMediaSearch`. Real yt-dlp and ffmpeg are exercised only by the integration tests.

---

## 2. Engine layer — two external tools

The engine has no long-lived state. Every operation is a short-lived process:

| Operation | Tool   | Invocation (abridged)                                                                                    |
| --------- | ------ | -------------------------------------------------------------------------------------------------------- |
| Search    | yt-dlp | `--flat-playlist --print "%(.{id,title,channel,duration,…})j" -- "ytsearch<N>:<query>"`                  |
| Resolve   | yt-dlp | `--format bestaudio/best --print "%(.{url,http_headers,duration,is_live,available_at})j" -- <watch URL>` |
| Decode    | ffmpeg | `-ss <pos> -user_agent … -headers … -request_size 1M -i <stream URL> -ac 2 -ar 48000 -f s16le pipe:1`    |

`YtDlpClient` implements both `IMediaSearch` and `IMediaResolver`. `FfmpegPcmSourceFactory` implements `IPcmSourceFactory`; each `IPcmSource` is one running ffmpeg whose stdout is raw PCM in the wire format (`AudioFormat`).

### YouTube specifics the engine handles

These were found by measurement and are easy to break by "simplifying":

- **Stream URLs are not usable immediately.** YouTube returns `403` for a few seconds after handing out a URL. yt-dlp reports when it becomes valid as `available_at`; `ResolveAsync` waits for it before returning, so a resolve takes roughly 3–8 s.
- **ffmpeg's default user agent is rejected.** The headers yt-dlp reports (`http_headers`) are passed on to ffmpeg.
- **Open-ended range requests are throttled** to about playback speed (~35 KB/s), so ffmpeg's seeking inside the container crawls. Bounded requests are served at full speed (~10 MB/s). ffmpeg 8.1+ splits reads with `-request_size` / `-initial_request_size`; with them a seek 5 hours into a 6-hour video starts in ~0.2 s instead of ~7 s. Older ffmpeg doesn't have these options (`Engine:HttpRequestSize = 0` disables them).
- **YouTube's JS challenges need a JavaScript runtime.** yt-dlp uses Deno for that; the server image ships it next to yt-dlp.

### Trust boundaries

- Video ids come from clients. `VideoId` only accepts the 11-character id shape before anything is built from it; yt-dlp would otherwise fetch arbitrary URLs from the server's network.
- Every argument goes through `ProcessStartInfo.ArgumentList` (no shell), and search queries are passed after `--` with a `ytsearchN:` prefix, so neither can become an option.
- ffmpeg is restricted to `https,tls,tcp,hls,crypto` with certificate verification on, so the stream URL can't point it at local files.
- A configured cookies file is copied per yt-dlp call: yt-dlp rewrites its cookie jar on exit, and concurrent calls would otherwise race on one file.

---

## 3. Domain layer — `IMediaPlayer`, `IMediaSearch`, `IMediaResolver`

These are the **only** engine types L3 code sees. They have no process or network references.

```csharp
public interface IMediaSearch
{
    Task<IReadOnlyList<MediaItem>> SearchAsync(string query, int limit, CancellationToken ct);
}

public interface IMediaResolver
{
    Task<ResolvedMedia> ResolveAsync(string videoId, CancellationToken ct);
}

public interface IMediaPlayer : IAsyncDisposable
{
    Task<PlayerSnapshot> PlayAsync(string videoId, CancellationToken ct);
    Task<PlayerSnapshot> PauseAsync(CancellationToken ct);
    Task<PlayerSnapshot> ResumeAsync(CancellationToken ct);
    Task<PlayerSnapshot> SeekToAsync(TimeSpan position, CancellationToken ct);
    Task<PlayerSnapshot> SetVolumeAsync(float volume, CancellationToken ct);
    Task StopAsync(CancellationToken ct);
    IAsyncEnumerable<PlaybackEvent> Events(CancellationToken ct);
    IAsyncEnumerable<byte[]> AudioPackets(CancellationToken ct);
}
```

`PlayerSnapshot` is the current playback snapshot. `PlaybackEvent` is incremental: position changes (every 500 ms while playing, and once when a track ends) and failures.

### `StreamingMediaPlayer`

The one `IMediaPlayer` implementation. While playing, a pipeline task reads PCM frames (20 ms each) from the current `IPcmSource`, applies volume, encodes Opus and publishes the packet to every `AudioPackets` listener.

- **Pacing.** ffmpeg decodes as fast as it can; the pipeline releases frames at playback speed, at most 3 frames (60 ms) ahead of the wall clock. Clients only buffer ~120 ms and drop anything beyond, so pacing has to happen on the server. The pipe between them provides back-pressure, so ffmpeg never runs far ahead.
- **Position** is "where this decode started + frames released × 20 ms". There is no player to poll.
- **Pause** kills ffmpeg and freezes the position. **Resume** and **seek** start a new ffmpeg at the position (`-ss`). **Volume** is a gain applied to the next frame. All of these take effect immediately.
- **Commands confirm audio.** Play, resume and seek return once the first frame is out. A stream that fails before producing audio fails the command itself (`play_failed`, …) instead of surfacing later.
- **Mid-track failures** (expired URL, a refused request) are retried up to twice: resolve a fresh URL and continue from the current position. Only then does a `PlaybackFailed("stream_failed")` event go out.
- **Track end** publishes a final snapshot with `IsPlaying = false` and the position at the duration. Resume on an ended track starts over.
- **Live streams** have no duration; seeking is ignored and resume rejoins the live edge.
- **Audio listeners** each get a bounded queue (one second) that drops the oldest packets, so a slow client can't stall playback or grow memory.

`IMediaSearch` is separate so tests can fake one without the other, and a future provider (e.g. SoundCloud) can plug into either side.

---

## 4. Session layer — thin TUI, snapshot push

The TUI is intentionally dumb: it sends typed commands and renders whatever `SessionState` arrives. The session is the state machine.

### State as a sealed record union (no `union` keyword)

```csharp
public abstract record SessionState;
public sealed record IdleState                                : SessionState;
public sealed record SearchResultsState(string Query,
        IReadOnlyList<MediaItem> Items)                       : SessionState;
public sealed record PlaybackState(string VideoId,
    TimeSpan Position, TimeSpan Duration,
    bool IsPlaying, float Volume)                         : SessionState;
public sealed record ErrorState(string Code, string Message,
        SessionState? Previous)                               : SessionState;
```

`ErrorState.Previous` lets the TUI render an error overlay without losing context — a small affordance that pays off in UX.

### State and audio streams

Command replies, state updates, and audio packets are separate flows:

| Channel           | Purpose                                                  | Direction        |
| ----------------- | -------------------------------------------------------- | ---------------- |
| Hub method return | Acknowledge a command, surface validation errors         | request/reply    |
| `StreamStates()`  | Continuous, eventually-consistent view of `SessionState` | server -> client |
| `StreamAudio()`   | Real-time paced Opus packets from the session's player   | server -> client |

Hub methods return `Task` (fire-and-forget) or `Task<SessionState>` for "what does the world look like right after this command". The stream is the source of truth; the reply is a convenience for clients that want a synchronous confirmation.

### Session lifecycle = client lifecycle

Each TUI run owns exactly one server session. Starting the client creates a fresh session; closing the client, losing the SignalR connection, or pressing Ctrl+C closes that session and disposes its player (killing any running ffmpeg). There is no reattach flow.

```mermaid
stateDiagram-v2
    [*] --> Created: CreateSession()
    Created --> Closed: client exit / disconnect / CloseSession(id)
    Closed --> [*]
```

`SessionManager` enforces:

- `MaxSessions` cap (default 3).
- Idle timeout as a final safety net for any session that is not otherwise closed.
- One player per session, disposed on close. Creating a session starts no process; ffmpeg only runs while something plays.

Searching stops playback: the results replace the player view, and position ticks from a still-running track would immediately overwrite them.

---

## 5. Transport layer — typed hub methods and streams

The interactive surface is a SignalR hub. Commands are typed hub methods; long-lived state/audio flows use SignalR server streaming.

```csharp
public interface ISessionClient   // server → client
{
    Task State(SessionState state);
}

public class SessionHub : Hub<ISessionClient>
{
    // Lifecycle
    public Task<Guid> CreateSession();
    public Task CloseSession(Guid id);

    // Commands (all require the session created on this connection)
    public Task<SessionState> Search(string query, int limit);
    public Task<SessionState> Play(string videoId);
    public Task<SessionState> Pause();
    public Task<SessionState> Resume();
    public Task<SessionState> SeekTo(TimeSpan position);
    public Task<SessionState> SetVolume(float volume);

    // Read
    public Task<SessionState> GetState();
    public IAsyncEnumerable<SessionState> StreamStates(CancellationToken ct);
    public IAsyncEnumerable<byte[]> StreamAudio(CancellationToken ct);
}
```

Plus thin REST for scripting / inspection:

| Verb     | Path                      | Purpose            |
| -------- | ------------------------- | ------------------ |
| `GET`    | `/v1/sessions`            | List sessions      |
| `POST`   | `/v1/sessions`            | Create session     |
| `DELETE` | `/v1/sessions/{id}`       | Close session      |
| `GET`    | `/v1/sessions/{id}/state` | Snapshot           |
| `GET`    | `/health`, `/alive`       | Liveness/readiness |

Auth: bearer token middleware applied to `/v1/*` and the hub. Health endpoints stay open.

---

## 6. End-to-end command flow

```mermaid
sequenceDiagram
    participant TUI
    participant Hub as SessionHub
    participant Sess as IMediaSession
    participant Player as StreamingMediaPlayer
    participant YtDlp as yt-dlp
    participant Ffmpeg as ffmpeg

    TUI->>Hub: CreateSession()
    Hub-->>TUI: id
    TUI->>Hub: StreamAudio(), StreamStates()

    TUI->>Hub: Search("lo-fi beats", 10)
    Hub->>Sess: SearchAsync(...)
    Sess->>YtDlp: ytsearch10:lo-fi beats
    YtDlp-->>Sess: MediaItem list
    Sess-->>TUI: SearchResultsState (reply + stream)

    TUI->>Hub: Play("dQw4w9WgXcQ")
    Hub->>Sess: PlayAsync(...)
    Sess->>Player: PlayAsync(...)
    Player->>YtDlp: resolve bestaudio
    YtDlp-->>Player: URL, headers, available_at
    Player->>Player: wait until available_at
    Player->>Ffmpeg: start at 0:00
    Ffmpeg-->>Player: first PCM frame
    Player-->>TUI: PlaybackState (reply)
    loop every 20 ms while playing
        Ffmpeg-->>Player: PCM frame
        Player-->>TUI: Opus packet (via StreamAudio)
    end
    loop every 500 ms
        Player-->>TUI: PlaybackState (via StreamStates)
    end
```

Reply + stream together let clients use either pattern. The TUI subscribes once and renders state stream updates; a script can call a single command and read the reply.

---

## 7. Composition root (DI registration)

```csharp
// Engine — stateless singletons
services.AddSingleton<YtDlpClient>();
services.AddSingleton<IMediaSearch>(sp => sp.GetRequiredService<YtDlpClient>());
services.AddSingleton<IMediaResolver>(sp => sp.GetRequiredService<YtDlpClient>());
services.AddSingleton<IPcmSourceFactory, FfmpegPcmSourceFactory>();

// One player per session, created by the SessionManager
services.AddSingleton<IMediaPlayerFactory, StreamingMediaPlayerFactory>();
services.AddSingleton<ISessionManager, SessionManager>();

// Options
services.AddOptions<MediaEngineOptions>().Bind(config.GetSection("Engine"));
services.AddOptions<SessionLimits>().Bind(config.GetSection("Session"));
```

`SessionManager` asks the factory for a new `IMediaPlayer`, wraps it in a `MediaSession` together with the shared `IMediaSearch`, and registers the result. Players are owned by their session, not the process:

```mermaid
flowchart TB
    subgraph Container["Docker container (one process)"]
        SM[SessionManager]
        YT[YtDlpClient<br/>shared, stateless]
        subgraph S1["Session A (user 1)"]
            P1[StreamingMediaPlayer] --> F1[ffmpeg]
        end
        subgraph S2["Session B (user 2)"]
            P2[StreamingMediaPlayer] --> F2[ffmpeg]
        end
        SM --> S1
        SM --> S2
        P1 --> YT
        P2 --> YT
    end
```

Implications:

- `MaxSessions` is a resource cap. A playing session costs one ffmpeg process plus Opus encoding; measured at roughly 4% of one CPU core and ~25 MB per playing session.
- A failure in one session's stream marks that session `ErrorState` — it never affects other sessions.
- Disposing a session is bounded by `DisposeTimeout`, so a stuck player can't block the idle sweeper.

---

## 8. Testing strategy

Three test tiers. Each tier has a distinct purpose; nothing leaks between them.

```mermaid
flowchart LR
    subgraph Unit["Unit (in-memory, fast)"]
        U1[Player pacing, pause/seek/resume,<br/>track end, retries — fake PCM sources]
        U2[yt-dlp output parsing, ffmpeg arguments,<br/>video id validation]
        U3[Session state transitions,<br/>SessionManager cap & timeout]
    end
    subgraph InProcess["In-process (no tools)"]
        I1[WebApplicationFactory + SignalR client<br/>with fake sessions]
    end
    subgraph Integration["Integration (real tools, real YouTube)"]
        D1[Search]
        D2[Resolve + decode at 0 and at a seek point]
        D3[Player play/pause/seek/resume]
    end
```

### Fakes

- `FakeMediaPlayer : IMediaPlayer, IMediaSearch` — scripted events on a `Channel<PlaybackEvent>`, deterministic search results.
- The player tests use a fake `IMediaResolver` and scripted `IPcmSource`s (a fixed number of frames then a clean or failed exit, or endless until killed).

### Integration tests

Tagged `Category=Integration` and marked `[ExternalToolsFact]`, which skips them unless `yt-dlp` and `ffmpeg` are on `PATH`. They take real wall-clock time and need network access. They use a stable, short Creative Commons clip and assert behavioural invariants (audio flows at playback speed, position moves), never exact timings. The `integration-test` Docker stage runs them with exactly the tools the server image ships.

---

## 9. Folder layout

```
src/BluKube.Server/
  Program.cs
  Hubs/
    SessionHub.cs
  Endpoints/
    SessionsEndpoints.cs
  Core/
    Domain/
      IMediaSearch.cs
      IMediaPlayer.cs
      IMediaResolver.cs
      PlaybackEvent.cs
      VideoId.cs
    Engine/
      YtDlp/
        YtDlpClient.cs
      Audio/
        IPcmSource.cs
        FfmpegPcmSource.cs
        OpusEncoder.cs
      Processes/
        ProcessRunner.cs
    Playback/
      StreamingMediaPlayer.cs
      AudioBroadcast.cs
      IMediaPlayerFactory.cs
    Session/
      IMediaSession.cs
      MediaSession.cs
      ISessionManager.cs
      SessionManager.cs
  Configuration/
    AuthOptions.cs
    MediaEngineOptions.cs
    SessionLimits.cs
src/BluKube.Contracts/
  MediaItem.cs
  SessionState.cs
  AudioFormat.cs
```

The contracts assembly contains wire-level records shared by the server and TUI. Server domain types stay private unless they are part of that wire contract.

---

## 10. Open questions / explicit non-goals

Captured so we don't accidentally design for them:

- **Queue management**: out of scope. The player handles one selected YouTube video at a time.
- **Reattach / multiple clients per session**: out of scope. A TUI run creates one session and closing that client closes the session.
- **Multiple sessions per server**: supported. Each session = one isolated `IMediaPlayer` (and, while playing, one ffmpeg). `MaxSessions` caps total resource usage.
- **Searching while playing**: not yet. Search currently stops playback because `SessionState` has one slot for either results or playback.
- **Session persistence**: out of scope. Sessions die on client exit, disconnect, idle reaping, or container shutdown.
- **HTTPS / TLS**: out of scope; reverse-proxy concern.
- **Authn beyond shared token**: out of scope.

---

## 11. Validation

The main validation commands are:

- `dotnet build BluKube.slnx`
- `dotnet test BluKube.slnx --filter 'Category!=Integration'`
- `docker build --target integration-test -t blukube-it . && docker run --rm blukube-it`
- `docker compose build && BLUKUBE_TOKEN=<token> docker compose up -d`
