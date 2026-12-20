using System.Threading.Channels;
using OpsPilot.Api.Workflow;

namespace OpsPilot.Api.Messaging;

public static class MessageTypes
{
    public const string RunRequested = "run.requested";
}

public sealed record RunRequested(Guid RunId);

/// <summary>Sends a message to the broker. Called only by the outbox publisher.</summary>
public interface IMessagePublisher
{
    Task PublishAsync(string type, string payload, CancellationToken ct);
}

/// <summary>Delivers run requests to workers. The handler's success acknowledges the message;
/// an exception rejects it (RabbitMQ moves it to the dead-letter queue).</summary>
public interface IRunQueueConsumer
{
    /// <summary>True when undelivered messages survive a restart (a real broker).</summary>
    bool IsDurable { get; }

    Task ConsumeAsync(Func<Guid, CancellationToken, Task> handler, int concurrency, CancellationToken ct);
}

/// <summary>In-process transport for local runs and tests.</summary>
public sealed class InMemoryBroker(ILogger<InMemoryBroker> log) : IMessagePublisher, IRunQueueConsumer
{
    public static readonly TimeSpan BusyRetryDelay = TimeSpan.FromSeconds(5);
    private readonly Channel<Guid> _runs = Channel.CreateUnbounded<Guid>();

    public bool IsDurable => false;

    public Task PublishAsync(string type, string payload, CancellationToken ct)
    {
        if (type != MessageTypes.RunRequested)
            throw new NotSupportedException($"Unknown message type {type}");
        var msg = Json.Deserialize<RunRequested>(payload)!;
        return _runs.Writer.WriteAsync(msg.RunId, ct).AsTask();
    }

    public async Task ConsumeAsync(Func<Guid, CancellationToken, Task> handler, int concurrency, CancellationToken ct)
    {
        var workers = Enumerable.Range(0, Math.Max(1, concurrency)).Select(async worker =>
        {
            await foreach (var runId in _runs.Reader.ReadAllAsync(ct))
            {
                try
                {
                    await handler(runId, ct);
                }
                catch (RunBusyException)
                {
                    _ = Task.Delay(BusyRetryDelay, ct).ContinueWith(_ => _runs.Writer.TryWrite(runId), TaskScheduler.Default);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogError(ex, "Run {RunId} handler failed", runId);
                }
            }
        });
        await Task.WhenAll(workers);
    }
}
