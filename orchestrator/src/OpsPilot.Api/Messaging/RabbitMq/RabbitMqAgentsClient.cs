using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.Options;
using OpsPilot.Api.Agents;
using OpsPilot.Api.Contracts;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace OpsPilot.Api.Messaging.RabbitMq;

/// <summary>
/// Request/reply over RabbitMQ (RPC with direct reply-to): each agent consumes its own queue, so agents
/// scale by adding consumers and survive restarts of either side. Same contract as the HTTP client.
/// </summary>
public sealed class RabbitMqAgentsClient(
    RabbitMqConnection connection,
    IOptions<AgentsOptions> options,
    ILogger<RabbitMqAgentsClient> log) : IAgentsClient, IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource<(bool Ok, string Body)>> _pending = new();
    private readonly SemaphoreSlim _lock = new(1, 1);
    private IChannel? _channel;

    public Task<Plan> PlanAsync(Incident incident, CancellationToken ct) =>
        CallAsync<Plan>("planner", new PlannerRequest(incident), ct);

    public Task<ResearchResult> ResearchAsync(Incident incident, Plan plan, CancellationToken ct) =>
        CallAsync<ResearchResult>("researcher", new ResearcherRequest(incident, plan with { Meta = null }), ct);

    public Task<Investigation> InvestigateAsync(Incident incident, Plan plan, IReadOnlyList<Finding> findings, CancellationToken ct) =>
        CallAsync<Investigation>("investigator", new InvestigatorRequest(incident, plan with { Meta = null }, findings), ct);

    public Task<Proposal> RespondAsync(AgentContext ctx, string? feedback, int revision, CancellationToken ct) =>
        CallAsync<Proposal>("responder", new ResponderRequest(
            ctx.Incident, ctx.Plan with { Meta = null }, ctx.Findings, ctx.Investigation, feedback, revision), ct);

    public Task<Review> ReviewAsync(AgentContext ctx, Proposal proposal, CancellationToken ct) =>
        CallAsync<Review>("reviewer", new ReviewerRequest(ctx.Incident, ctx.Findings, ctx.Investigation, proposal with { Meta = null }), ct);

    private async Task<T> CallAsync<T>(string agent, object request, CancellationToken ct)
    {
        var timeout = TimeSpan.FromSeconds(options.Value.TimeoutSeconds);
        var correlationId = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<(bool, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[correlationId] = tcs;
        try
        {
            var channel = await GetChannelAsync(ct);
            var props = new BasicProperties
            {
                CorrelationId = correlationId,
                ReplyTo = Topology.DirectReplyTo,
                ContentType = "application/json",
                Expiration = ((int)timeout.TotalMilliseconds).ToString(), // nobody waits for it after that
            };
            await _lock.WaitAsync(ct);
            try
            {
                await channel.BasicPublishAsync("", Topology.AgentQueue(agent), mandatory: false, props,
                    Encoding.UTF8.GetBytes(Json.Serialize(request)), ct);
            }
            finally
            {
                _lock.Release();
            }

            var (ok, body) = await tcs.Task.WaitAsync(timeout, ct);
            if (!ok) throw new AgentCallException(agent, body);
            return Json.Deserialize<T>(body) ?? throw new AgentCallException(agent, "empty response");
        }
        catch (TimeoutException)
        {
            throw new AgentCallException(agent, $"no reply within {timeout.TotalSeconds:0} s");
        }
        finally
        {
            _pending.TryRemove(correlationId, out _);
        }
    }

    private async Task<IChannel> GetChannelAsync(CancellationToken ct)
    {
        if (_channel is { IsOpen: true }) return _channel;
        await _lock.WaitAsync(ct);
        try
        {
            if (_channel is { IsOpen: true }) return _channel;
            var conn = await connection.GetAsync(ct);
            var channel = await conn.CreateChannelAsync(cancellationToken: ct);
            var consumer = new AsyncEventingBasicConsumer(channel);
            consumer.ReceivedAsync += (_, ea) =>
            {
                var id = ea.BasicProperties.CorrelationId;
                if (id is not null && _pending.TryGetValue(id, out var waiter))
                {
                    var ok = !(ea.BasicProperties.Headers?.TryGetValue("status", out var s) == true
                               && Encoding.UTF8.GetString((byte[])s!) == "error");
                    waiter.TrySetResult((ok, Encoding.UTF8.GetString(ea.Body.Span)));
                }
                else
                {
                    log.LogDebug("Late or unknown reply {CorrelationId} ignored", id);
                }
                return Task.CompletedTask;
            };
            // Direct reply-to: consume the pseudo-queue on the same channel before publishing (no reply queue to manage).
            await channel.BasicConsumeAsync(Topology.DirectReplyTo, autoAck: true, consumer, ct);
            _channel = channel;
            return channel;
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
