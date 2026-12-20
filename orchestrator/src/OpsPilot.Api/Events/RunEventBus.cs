using System.Collections.Concurrent;
using System.Threading.Channels;

namespace OpsPilot.Api.Events;

public sealed record RunEvent(Guid RunId, string Type, object Data);

/// <summary>Fan-out of run progress to live subscribers (SSE). In-process on purpose: with several
/// orchestrator instances this would sit on Redis pub/sub or a RabbitMQ fanout exchange.</summary>
public interface IRunEventBus
{
    void Publish(RunEvent e);
    IDisposable Subscribe(Guid runId, out ChannelReader<RunEvent> reader);
}

public sealed class InMemoryRunEventBus : IRunEventBus
{
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<Guid, Channel<RunEvent>>> _subs = new();

    public void Publish(RunEvent e)
    {
        if (!_subs.TryGetValue(e.RunId, out var channels)) return;
        foreach (var ch in channels.Values)
            ch.Writer.TryWrite(e); // bounded + DropOldest: a slow browser never blocks the workflow
    }

    public IDisposable Subscribe(Guid runId, out ChannelReader<RunEvent> reader)
    {
        var id = Guid.NewGuid();
        var channel = Channel.CreateBounded<RunEvent>(new BoundedChannelOptions(256) { FullMode = BoundedChannelFullMode.DropOldest });
        _subs.GetOrAdd(runId, _ => new()).TryAdd(id, channel);
        reader = channel.Reader;
        return new Unsubscriber(() =>
        {
            if (_subs.TryGetValue(runId, out var channels))
            {
                channels.TryRemove(id, out _);
                if (channels.IsEmpty) _subs.TryRemove(runId, out _);
            }
            channel.Writer.TryComplete();
        });
    }

    private sealed class Unsubscriber(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }
}
