using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OpsPilot.Api.Data;
using OpsPilot.Api.Domain;
using OpsPilot.Api.Messaging;

namespace OpsPilot.Api.Workflow;

/// <summary>Consumes run requests and executes them. With the in-memory transport, runs interrupted by
/// a restart are queued again on start-up; with RabbitMQ the broker redelivers unacknowledged messages.</summary>
public sealed class WorkflowWorker(
    IRunQueueConsumer consumer,
    IServiceScopeFactory scopes,
    OutboxSignal outbox,
    IOptions<WorkflowOptions> options,
    ILogger<WorkflowWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!consumer.IsDurable)
            await RequeueInterruptedRunsAsync(stoppingToken);

        try
        {
            await consumer.ConsumeAsync(async (runId, ct) =>
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<IncidentWorkflow>().ExecuteAsync(runId, ct);
            }, options.Value.Workers, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // shutting down
        }
    }

    private async Task RequeueInterruptedRunsAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpsPilotDbContext>();
        var inProgress = new[] { RunStatus.Queued, RunStatus.Planning, RunStatus.Researching, RunStatus.Investigating, RunStatus.Responding, RunStatus.Reviewing };
        // Single process with an in-memory queue: any lease left over belongs to our previous life.
        await db.Runs.Where(r => r.LeaseOwner != null)
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.LeaseOwner, (Guid?)null).SetProperty(r => r.LeaseExpiresAt, (DateTime?)null), ct);
        var stuck = await db.Runs.Where(r => inProgress.Contains(r.Status)).Select(r => r.Id).ToListAsync(ct);
        foreach (var id in stuck)
            db.Enqueue(MessageTypes.RunRequested, new RunRequested(id));
        await db.SaveChangesAsync(ct);
        if (stuck.Count > 0)
        {
            outbox.Notify();
            log.LogWarning("Re-queued {Count} run(s) interrupted by a restart", stuck.Count);
        }
    }
}
