using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpsPilot.Api.Contracts;
using OpsPilot.Api.Data;
using OpsPilot.Api.Domain;
using OpsPilot.Api.Events;
using OpsPilot.Api.Messaging;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;

namespace OpsPilot.Api.Endpoints;

public static class IncidentEndpoints
{
    public static IEndpointRouteBuilder MapIncidentEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/incidents").WithTags("Incidents");

        group.MapPost("/", async (CreateIncidentRequest req, OpsPilotDbContext db, OutboxSignal outbox, CancellationToken ct) =>
        {
            var errors = Validate(req);
            if (errors.Count > 0)
                return Results.ValidationProblem(errors);

            var run = new IncidentRun
            {
                Title = req.Title.Trim(),
                Description = req.Description.Trim(),
                Service = string.IsNullOrWhiteSpace(req.Service) ? null : req.Service.Trim(),
                Severity = req.Severity ?? "medium",
            };
            db.Runs.Add(run);
            db.Enqueue(MessageTypes.RunRequested, new RunRequested(run.Id)); // same transaction as the run
            await db.SaveChangesAsync(ct);
            outbox.Notify();
            return Results.Accepted($"/api/incidents/{run.Id}", ToSummary(run));
        });

        group.MapGet("/", async (OpsPilotDbContext db, int? take, CancellationToken ct) =>
        {
            var runs = await db.Runs.AsNoTracking()
                .OrderByDescending(r => r.CreatedAt)
                .Take(Math.Clamp(take ?? 20, 1, 100))
                .ToListAsync(ct);
            return Results.Ok(runs.Select(ToSummary));
        });

        group.MapGet("/{id:guid}", async (Guid id, OpsPilotDbContext db, CancellationToken ct) =>
        {
            var run = await Load(db, id, ct);
            return run is null ? Results.NotFound() : Results.Ok(ToDetails(run));
        });

        group.MapGet("/{id:guid}/report", async (Guid id, OpsPilotDbContext db, CancellationToken ct) =>
        {
            var run = await Load(db, id, ct);
            return run is null ? Results.NotFound() : Results.Text(ReportRenderer.ToMarkdown(run), "text/markdown; charset=utf-8");
        });

        group.MapPost("/{id:guid}/approvals", async (Guid id, ApprovalRequest req, OpsPilotDbContext db, IRunEventBus events, CancellationToken ct) =>
        {
            var run = await db.Runs.Include(r => r.Approvals).SingleOrDefaultAsync(r => r.Id == id, ct);
            if (run is null) return Results.NotFound();
            if (run.Status != RunStatus.AwaitingApproval)
                return Results.Problem($"Run is {run.Status}, not waiting for approval.", statusCode: StatusCodes.Status409Conflict);
            if (req.Decisions is not { Count: > 0 })
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["decisions"] = ["At least one decision is required."] });

            foreach (var d in req.Decisions)
            {
                var approval = run.Approvals.SingleOrDefault(a => a.ActionOrder == d.ActionOrder);
                if (approval is null)
                    return Results.ValidationProblem(new Dictionary<string, string[]> { ["action_order"] = [$"Action #{d.ActionOrder} does not need approval."] });
                if (d.Decision is not ("approve" or "reject"))
                    return Results.ValidationProblem(new Dictionary<string, string[]> { ["decision"] = ["Use approve or reject."] });
                approval.Decision = d.Decision == "approve" ? ApprovalDecision.Approved : ApprovalDecision.Rejected;
                approval.Comment = d.Comment;
                approval.DecidedBy = string.IsNullOrWhiteSpace(req.DecidedBy) ? "anonymous" : req.DecidedBy.Trim();
                approval.DecidedAt = DateTime.UtcNow;
            }

            var pending = run.Approvals.Count(a => a.Decision == ApprovalDecision.Pending);
            if (pending == 0)
            {
                run.Status = RunStatus.Completed;
                run.CompletedAt = DateTime.UtcNow;
            }
            run.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);

            events.Publish(new RunEvent(id, "approval_decided", new
            {
                decisions = req.Decisions.Select(d => new { action_order = d.ActionOrder, d.Decision }),
                pending,
            }));
            if (pending == 0) events.Publish(new RunEvent(id, "status", new { status = run.Status }));
            return Results.Ok(new { status = run.Status, pending });
        });

        // Live progress as Server-Sent Events: a snapshot first, then every status change and agent step.
        group.MapGet("/{id:guid}/events", async (Guid id, OpsPilotDbContext db, IRunEventBus events, CancellationToken ct) =>
        {
            var exists = await db.Runs.AnyAsync(r => r.Id == id, ct);
            return exists ? TypedResults.ServerSentEvents(Stream(id, db, events, ct)) : Results.NotFound();
        });

        return app;
    }

    private static async IAsyncEnumerable<SseItem<object>> Stream(
        Guid id, OpsPilotDbContext db, IRunEventBus events, [EnumeratorCancellation] CancellationToken ct)
    {
        using var subscription = events.Subscribe(id, out var reader); // subscribe before the snapshot: no gap
        var run = await Load(db, id, ct);
        yield return new SseItem<object>(ToDetails(run!), "snapshot");
        if (run!.Status.IsTerminal()) yield break;

        while (!ct.IsCancellationRequested)
        {
            RunEvent? e = null;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                try { e = await reader.ReadAsync(timeout.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                catch (System.Threading.Channels.ChannelClosedException) { yield break; }
            }
            if (e is null)
            {
                yield return new SseItem<object>(new { }, "ping"); // keeps proxies from closing an idle stream
                continue;
            }
            yield return new SseItem<object>(e.Data, e.Type);
            if (e.Type == "status" && Json.Deserialize<StatusPayload>(Json.Serialize(e.Data))?.Status.IsTerminal() == true)
                yield break;
        }
    }

    private sealed record StatusPayload(RunStatus Status);

    private static Task<IncidentRun?> Load(OpsPilotDbContext db, Guid id, CancellationToken ct) =>
        db.Runs.AsNoTracking()
            .Include(r => r.Steps.OrderBy(s => s.Sequence))
            .Include(r => r.Approvals.OrderBy(a => a.ActionOrder))
            .SingleOrDefaultAsync(r => r.Id == id, ct);

    private static Dictionary<string, string[]> Validate(CreateIncidentRequest req)
    {
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(req, new ValidationContext(req), results, validateAllProperties: true);
        return results
            .SelectMany(r => r.MemberNames.DefaultIfEmpty(""), (r, m) => (Member: JsonNamingPolicy.SnakeCaseLower.ConvertName(m), r.ErrorMessage ?? "invalid"))
            .GroupBy(x => x.Member)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Item2).ToArray());
    }

    private static RunSummaryDto ToSummary(IncidentRun r) =>
        new(r.Id, r.Title, r.Service, r.Severity, r.Status, r.Revisions, r.CreatedAt, r.CompletedAt);

    private static RunDetailsDto ToDetails(IncidentRun r) => new(
        r.Id, r.Title, r.Description, r.Service, r.Severity, r.Status, r.Revisions, r.CreatedAt, r.CompletedAt, r.Error,
        Json.Deserialize<Proposal>(r.FinalProposalJson), Json.Deserialize<Review>(r.FinalReviewJson),
        Json.Deserialize<Investigation>(r.Steps.LastOrDefault(s => s.Agent == "investigator" && s.Succeeded)?.OutputJson),
        r.Approvals.OrderBy(a => a.ActionOrder).Select(a => new ApprovalDto(
            a.ActionOrder, a.Title, a.Command, a.Rollback, a.Decision, a.DecidedBy, a.Comment, a.DecidedAt)).ToList(),
        r.Steps.OrderBy(s => s.Sequence).Select(s => new RunStepDto(
            s.Sequence, s.Agent, s.Revision, s.Succeeded, s.DurationMs, s.StartedAt,
            s.OutputJson is null ? null : JsonDocument.Parse(s.OutputJson).RootElement)).ToList());
}
