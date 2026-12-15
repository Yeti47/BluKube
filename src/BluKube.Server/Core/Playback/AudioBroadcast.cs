using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace BluKube.Server.Core.Playback;

/// <summary>
/// Fans encoded audio packets out to any number of listeners. Each listener
/// has a small bounded queue; a listener that falls behind loses its oldest
/// packets instead of holding up playback or growing memory.
/// </summary>
internal sealed class AudioBroadcast
{
    // One second of 20 ms frames.
    private const int ListenerQueueFrames = 50;

    private readonly ConcurrentDictionary<Guid, Channel<byte[]>> _listeners = new();
    private volatile bool _completed;

    public void Publish(byte[] packet)
    {
        foreach (var listener in _listeners.Values)
            listener.Writer.TryWrite(packet);
    }

    public async IAsyncEnumerable<byte[]> Subscribe([EnumeratorCancellation] CancellationToken ct)
    {
        var channel = Channel.CreateBounded<byte[]>(
            new BoundedChannelOptions(ListenerQueueFrames)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = true,
            }
        );
        var key = Guid.NewGuid();
        _listeners[key] = channel;
        if (_completed)
            channel.Writer.TryComplete();

        try
        {
            await foreach (var packet in channel.Reader.ReadAllAsync(ct))
                yield return packet;
        }
        finally
        {
            _listeners.TryRemove(key, out _);
        }
    }

    public void Complete()
    {
        _completed = true;
        foreach (var listener in _listeners.Values)
            listener.Writer.TryComplete();
    }
}
