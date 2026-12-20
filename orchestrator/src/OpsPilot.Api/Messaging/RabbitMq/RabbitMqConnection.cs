using Microsoft.Extensions.Options;
using RabbitMQ.Client;

namespace OpsPilot.Api.Messaging.RabbitMq;

public sealed class MessagingOptions
{
    public const string Section = "Messaging";

    /// <summary>"inmemory" (single process) or "rabbitmq".</summary>
    public string Transport { get; set; } = "inmemory";

    public string RabbitMqUri { get; set; } = "amqp://guest:guest@localhost:5672";

    public bool UseRabbitMq => Transport.Equals("rabbitmq", StringComparison.OrdinalIgnoreCase);
}

public static class Topology
{
    public const string Exchange = "opspilot";
    public const string DeadLetterExchange = "opspilot.dlx";
    public const string RunsQueue = "opspilot.runs";
    public const string RunsDeadLetterQueue = "opspilot.runs.dlq";
    public const string DirectReplyTo = "amq.rabbitmq.reply-to";

    /// <summary>One queue per agent; the Python service declares the same queues and consumes them.</summary>
    public static string AgentQueue(string agent) => $"opspilot.agents.{agent}";

    public static async Task DeclareRunsAsync(IChannel ch, CancellationToken ct)
    {
        await ch.ExchangeDeclareAsync(Exchange, ExchangeType.Direct, durable: true, cancellationToken: ct);
        await ch.ExchangeDeclareAsync(DeadLetterExchange, ExchangeType.Direct, durable: true, cancellationToken: ct);
        await ch.QueueDeclareAsync(RunsDeadLetterQueue, durable: true, exclusive: false, autoDelete: false, cancellationToken: ct);
        await ch.QueueBindAsync(RunsDeadLetterQueue, DeadLetterExchange, MessageTypes.RunRequested, cancellationToken: ct);
        await ch.QueueDeclareAsync(RunsQueue, durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object?>
            {
                ["x-dead-letter-exchange"] = DeadLetterExchange,
                ["x-queue-type"] = "quorum",          // replicated, survives a broker node loss
                ["x-delivery-limit"] = 100,           // poison-message guard (busy retries every 5 s also count)
            }, cancellationToken: ct);
        await ch.QueueBindAsync(RunsQueue, Exchange, MessageTypes.RunRequested, cancellationToken: ct);
    }
}

/// <summary>One long-lived connection per process (the recommended RabbitMQ pattern), created lazily
/// with retries so the API can start before the broker is ready.</summary>
public sealed class RabbitMqConnection(IOptions<MessagingOptions> options, ILogger<RabbitMqConnection> log) : IAsyncDisposable
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private IConnection? _connection;

    public async Task<IConnection> GetAsync(CancellationToken ct)
    {
        if (_connection is { IsOpen: true }) return _connection;
        await _lock.WaitAsync(ct);
        try
        {
            if (_connection is { IsOpen: true }) return _connection;
            var factory = new ConnectionFactory
            {
                Uri = new Uri(options.Value.RabbitMqUri),
                ClientProvidedName = "opspilot-orchestrator",
                AutomaticRecoveryEnabled = true,
                TopologyRecoveryEnabled = true,
            };
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    _connection = await factory.CreateConnectionAsync(ct);
                    log.LogInformation("Connected to RabbitMQ");
                    return _connection;
                }
                catch (Exception ex) when (attempt < 30 && !ct.IsCancellationRequested)
                {
                    log.LogWarning("RabbitMQ not reachable yet (attempt {Attempt}): {Error}", attempt, ex.Message);
                    await Task.Delay(TimeSpan.FromSeconds(Math.Min(attempt, 5)), ct);
                }
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    public bool IsOpen => _connection?.IsOpen == true;

    public async ValueTask DisposeAsync()
    {
        if (_connection is not null) await _connection.DisposeAsync();
    }
}
