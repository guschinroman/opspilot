using Microsoft.EntityFrameworkCore;
using OpsPilot.Api.Data;
using OpsPilot.Api.Domain;

namespace OpsPilot.Api.Messaging;

/// <summary>Lets request handlers wake the outbox publisher right after a commit.</summary>
public sealed class OutboxSignal
{
    private readonly SemaphoreSlim _signal = new(0);
    public void Notify() { if (_signal.CurrentCount == 0) _signal.Release(); }
    public Task WaitAsync(TimeSpan timeout, CancellationToken ct) => _signal.WaitAsync(timeout, ct);
}

public static class OutboxExtensions
{
    public static void Enqueue<T>(this OpsPilotDbContext db, string type, T message) =>
        db.Outbox.Add(new OutboxMessage { Type = type, Payload = Json.Serialize(message) });
}

/// <summary>Publishes outbox rows in order. At-least-once: a message may be sent twice after a crash,
/// so consumers are idempotent (IncidentWorkflow ignores runs that are not in progress).</summary>
public sealed class OutboxPublisher(
    IServiceScopeFactory scopes,
    IMessagePublisher publisher,
    OutboxSignal signal,
    ILogger<OutboxPublisher> log) : BackgroundService
{
    private const int MaxAttempts = 10;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var published = await PublishBatchAsync(stoppingToken);
                if (published == 0)
                    await signal.WaitAsync(TimeSpan.FromSeconds(2), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Outbox loop failed");
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
        }
    }

    public async Task<int> PublishBatchAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpsPilotDbContext>();
        var batch = await db.Outbox
            .Where(m => m.PublishedAt == null && m.Attempts < MaxAttempts)
            .OrderBy(m => m.Id).Take(50).ToListAsync(ct);

        var published = 0;
        foreach (var msg in batch)
        {
            try
            {
                await publisher.PublishAsync(msg.Type, msg.Payload, ct);
                msg.PublishedAt = DateTime.UtcNow;
                published++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                msg.Attempts++;
                msg.LastError = ex.Message;
                log.LogWarning(ex, "Could not publish outbox message {Id} (attempt {Attempt})", msg.Id, msg.Attempts);
                break; // keep ordering: retry this one first next time
            }
        }
        await db.SaveChangesAsync(CancellationToken.None);
        return published;
    }
}
