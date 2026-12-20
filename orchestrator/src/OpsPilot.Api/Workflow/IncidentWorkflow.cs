using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OpsPilot.Api.Agents;
using OpsPilot.Api.Contracts;
using OpsPilot.Api.Data;
using OpsPilot.Api.Domain;
using OpsPilot.Api.Events;

namespace OpsPilot.Api.Workflow;

/// <summary>
/// The orchestration logic:
/// Planner -> Researcher (RAG) -> Investigator (MCP tools) -> (Responder -> Reviewer) x N -> human approval.
/// The state lives here, not in the agents: every step is persisted, so a run can be audited
/// afterwards and the agents stay stateless and horizontally scalable.
/// </summary>
public sealed class IncidentWorkflow(
    OpsPilotDbContext db,
    IAgentsClient agents,
    IRunEventBus events,
    WorkerIdentity worker,
    TimeProvider clock,
    IOptions<WorkflowOptions> options,
    ILogger<IncidentWorkflow> log)
{
    public static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(5);

    public async Task ExecuteAsync(Guid runId, CancellationToken ct)
    {
        var run = await db.Runs.Include(r => r.Steps).Include(r => r.Approvals).SingleOrDefaultAsync(r => r.Id == runId, ct);
        if (run is null || !run.Status.IsInProgress())
            return; // unknown, finished or waiting for a human: nothing to do (makes redelivery harmless)

        using var scope = log.BeginScope(new Dictionary<string, object> { ["RunId"] = runId });
        if (!await TryAcquireLease(run, ct))
            throw new RunBusyException(runId);

        if (run.Steps.Count > 0)
        {
            // A previous attempt died half-way (crash, redelivered message). Agents are stateless: start over.
            log.LogWarning("Restarting run that was interrupted after {Steps} step(s)", run.Steps.Count);
            db.Steps.RemoveRange(run.Steps);
            run.Steps.Clear();
            run.Revisions = 0;
        }

        var incident = new Incident(run.Title, run.Description, run.Service, run.Severity);
        try
        {
            await SetStatus(run, RunStatus.Planning, ct);
            var plan = await Step(run, "planner", 0, () => agents.PlanAsync(incident, ct), Summaries.Plan, ct);

            await SetStatus(run, RunStatus.Researching, ct);
            var research = await Step(run, "researcher", 0, () => agents.ResearchAsync(incident, plan, ct), Summaries.Research, ct);

            await SetStatus(run, RunStatus.Investigating, ct);
            var investigation = await Step(run, "investigator", 0,
                () => agents.InvestigateAsync(incident, plan, research.Findings, ct), Summaries.Investigation, ct);

            var context = new AgentContext(incident, plan, research.Findings, investigation);
            var (proposal, review) = await ReviewLoop(run, context, ct);

            run.FinalProposalJson = Json.Serialize(proposal);
            run.FinalReviewJson = Json.Serialize(review);

            if (!review.Approved)
            {
                // Out of revisions without approval: a human decides, the system does not guess.
                await Finish(run, RunStatus.NeedsHumanReview, ct);
                return;
            }

            var risky = proposal.Actions.Where(a => a.Risk == "high").ToList();
            if (options.Value.RequireApprovalForHighRisk && risky.Count > 0)
            {
                ReleaseLease(run);
                run.Approvals.AddRange(risky.Select(a => new ActionApproval
                {
                    RunId = run.Id, ActionOrder = a.Order, Title = a.Title, Command = a.Command, Rollback = a.Rollback,
                }));
                await SetStatus(run, RunStatus.AwaitingApproval, ct);
                events.Publish(new RunEvent(run.Id, "approval_requested", new
                {
                    actions = risky.Select(a => new { order = a.Order, title = a.Title, command = a.Command, rollback = a.Rollback }),
                }));
                log.LogInformation("Waiting for human approval of {Count} high-risk action(s)", risky.Count);
                return;
            }

            await Finish(run, RunStatus.Completed, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogError(ex, "Run failed");
            run.Error = ex.Message;
            await Finish(run, RunStatus.Failed, CancellationToken.None);
        }
    }

    private async Task<(Proposal, Review)> ReviewLoop(IncidentRun run, AgentContext context, CancellationToken ct)
    {
        string? feedback = null;
        Proposal? proposal = null;
        Review? review = null;
        var max = Math.Max(0, options.Value.MaxRevisions);

        for (var revision = 0; revision <= max; revision++)
        {
            await SetStatus(run, RunStatus.Responding, ct);
            var (fb, rev) = (feedback, revision);
            proposal = await Step(run, "responder", revision, () => agents.RespondAsync(context, fb, rev, ct), Summaries.Proposal, ct);

            await SetStatus(run, RunStatus.Reviewing, ct);
            var current = proposal;
            review = await Step(run, "reviewer", revision, () => agents.ReviewAsync(context, current, ct), Summaries.Review, ct);

            run.Revisions = revision;
            if (review.Approved)
                break;
            feedback = review.Feedback;
            log.LogInformation("Reviewer rejected revision {Revision} (score {Score}): {Feedback}", revision, review.Score, review.Feedback);
        }
        return (proposal!, review!);
    }

    private async Task<T> Step<T>(IncidentRun run, string agent, int revision, Func<Task<T>> call, Func<T, string> summarize, CancellationToken ct)
    {
        var step = new RunStep { RunId = run.Id, Agent = agent, Revision = revision, Sequence = run.Steps.Count + 1, StartedAt = DateTime.UtcNow };
        var sw = Stopwatch.StartNew();
        var summary = "";
        try
        {
            var result = await call();
            step.Succeeded = true;
            step.OutputJson = Json.Serialize(result);
            summary = summarize(result);
            return result;
        }
        catch (Exception ex)
        {
            step.OutputJson = Json.Serialize(new { error = ex.Message });
            summary = ex.Message;
            throw;
        }
        finally
        {
            step.DurationMs = sw.ElapsedMilliseconds;
            run.Steps.Add(step);
            run.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(CancellationToken.None);
            events.Publish(new RunEvent(run.Id, "step_completed", new
            {
                sequence = step.Sequence, agent, revision, ok = step.Succeeded, duration_ms = step.DurationMs, summary,
            }));
        }
    }

    private async Task<bool> TryAcquireLease(IncidentRun run, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var until = now + LeaseDuration;
        // Atomic compare-and-set in the database: of two workers holding the same message, exactly one wins.
        var won = await db.Runs
            .Where(r => r.Id == run.Id && (r.LeaseExpiresAt == null || r.LeaseExpiresAt < now || r.LeaseOwner == worker.Id))
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.LeaseOwner, worker.Id).SetProperty(r => r.LeaseExpiresAt, until), ct);
        if (won == 0) return false;
        var entry = db.Entry(run);
        entry.Property(r => r.LeaseOwner).CurrentValue = entry.Property(r => r.LeaseOwner).OriginalValue = worker.Id;
        entry.Property(r => r.LeaseExpiresAt).CurrentValue = entry.Property(r => r.LeaseExpiresAt).OriginalValue = until;
        return true;
    }

    private static void ReleaseLease(IncidentRun run)
    {
        run.LeaseOwner = null;
        run.LeaseExpiresAt = null;
    }

    private async Task SetStatus(IncidentRun run, RunStatus status, CancellationToken ct)
    {
        if (run.LeaseOwner == worker.Id)
            run.LeaseExpiresAt = clock.GetUtcNow().UtcDateTime + LeaseDuration; // heartbeat
        run.Status = status;
        run.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        events.Publish(new RunEvent(run.Id, "status", new { status }));
    }

    private async Task Finish(IncidentRun run, RunStatus status, CancellationToken ct)
    {
        ReleaseLease(run);
        run.CompletedAt = DateTime.UtcNow;
        await SetStatus(run, status, ct);
        log.LogInformation("Run finished with {Status} after {Revisions} revision(s)", status, run.Revisions);
    }
}

/// <summary>This process's identity for run leases.</summary>
public sealed class WorkerIdentity
{
    public Guid Id { get; } = Guid.NewGuid();
}

/// <summary>Another live worker owns the run; the message should be retried later.</summary>
public sealed class RunBusyException(Guid runId) : Exception($"Run {runId} is owned by another worker");

/// <summary>One-line, human-readable summaries of agent outputs for the live progress feed.</summary>
internal static class Summaries
{
    public static string Plan(Plan p) => $"{p.Hypotheses.Count} hypothesis(es): {string.Join("; ", p.Hypotheses)}";

    public static string Research(ResearchResult r) =>
        "Runbooks: " + string.Join(", ", r.Findings.Where(f => f.Sources.Count > 0).Select(f => f.Sources[0].DocId).Distinct());

    public static string Investigation(Investigation i) => i.Skipped
        ? i.Conclusion
        : $"{i.ToolCalls?.Count ?? 0} tool call(s). {i.Conclusion}";

    public static string Proposal(Proposal p) =>
        $"{p.Actions.Count} actions, {p.Actions.Count(a => a.Risk == "high")} high risk";

    public static string Review(Review r) => r.Approved
        ? $"Approved ({r.Score}/10)"
        : $"Sent back ({r.Score}/10): {string.Join(" ", r.Issues)}";
}
