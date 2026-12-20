using System.Text;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using OpsPilot.Api.Workflow;

namespace OpsPilot.Api.Messaging.RabbitMq;

/// <summary>Publishes outbox messages with publisher confirms: PublishAsync returns only after the
/// broker has the message, so the outbox row is marked as sent only when it really is.</summary>
public sealed class RabbitMqPublisher(RabbitMqConnection connection) : IMessagePublisher, IAsyncDisposable
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private IChannel? _channel;

    public async Task PublishAsync(string type, string payload, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            if (_channel is not { IsOpen: true })
            {
                var conn = await connection.GetAsync(ct);
                _channel = await conn.CreateChannelAsync(new CreateChannelOptions(
                    publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), ct);
                await Topology.DeclareRunsAsync(_channel, ct);
            }
            var props = new BasicProperties
            {
                Persistent = true,
                ContentType = "application/json",
                Type = type,
                MessageId = Guid.NewGuid().ToString(),
            };
            await _channel.BasicPublishAsync(Topology.Exchange, type, mandatory: true, props, Encoding.UTF8.GetBytes(payload), ct);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_channel is not null) await _channel.DisposeAsync();
    }
}

/// <summary>Competing consumers on the durable runs queue: manual ack after the workflow step,
/// prefetch = worker count, so a crashed worker's messages go back to the queue.</summary>
public sealed class RabbitMqRunConsumer(RabbitMqConnection connection, ILogger<RabbitMqRunConsumer> log) : IRunQueueConsumer
{
    public static readonly TimeSpan BusyRetryDelay = TimeSpan.FromSeconds(5);

    public bool IsDurable => true;

    public async Task ConsumeAsync(Func<Guid, CancellationToken, Task> handler, int concurrency, CancellationToken ct)
    {
        var conn = await connection.GetAsync(ct);
        await using var channel = await conn.CreateChannelAsync(
            new CreateChannelOptions(false, false, consumerDispatchConcurrency: (ushort)Math.Max(1, concurrency)), ct);
        await Topology.DeclareRunsAsync(channel, ct);
        await channel.BasicQosAsync(0, (ushort)Math.Max(1, concurrency), global: false, ct);

        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += async (_, ea) =>
        {
            Guid runId;
            try
            {
                runId = Json.Deserialize<RunRequested>(Encoding.UTF8.GetString(ea.Body.Span))!.RunId;
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Malformed run message, dead-lettering it");
                await channel.BasicRejectAsync(ea.DeliveryTag, requeue: false, CancellationToken.None);
                return;
            }

            try
            {
                await handler(runId, ct);
                await channel.BasicAckAsync(ea.DeliveryTag, multiple: false, CancellationToken.None);
            }
            catch (RunBusyException)
            {
                // Another instance owns the run (or a crashed one whose lease has not expired yet): try later.
                await Task.Delay(BusyRetryDelay, CancellationToken.None);
                await channel.BasicNackAsync(ea.DeliveryTag, multiple: false, requeue: true, CancellationToken.None);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                await channel.BasicNackAsync(ea.DeliveryTag, multiple: false, requeue: true, CancellationToken.None);
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Run {RunId} handler crashed, returning the message to the queue", runId);
                await channel.BasicNackAsync(ea.DeliveryTag, multiple: false, requeue: true, CancellationToken.None);
            }
        };

        await channel.BasicConsumeAsync(Topology.RunsQueue, autoAck: false, consumer, ct);
        log.LogInformation("Consuming {Queue} with {Concurrency} worker(s)", Topology.RunsQueue, concurrency);
        await Task.Delay(Timeout.Infinite, ct);
    }
}
