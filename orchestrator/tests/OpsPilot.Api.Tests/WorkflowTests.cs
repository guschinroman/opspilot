using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OpsPilot.Api.Agents;
using OpsPilot.Api.Data;
using OpsPilot.Api.Domain;
using OpsPilot.Api.Events;
using OpsPilot.Api.Workflow;

namespace OpsPilot.Api.Tests;

public sealed class WorkflowTests : IDisposable
{
    private readonly SqliteConnection _conn = new("Data Source=:memory:");
    private readonly OpsPilotDbContext _db;

    public WorkflowTests()
    {
        _conn.Open();
        _db = new OpsPilotDbContext(new DbContextOptionsBuilder<OpsPilotDbContext>().UseSqlite(_conn).Options);
        _db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _db.Dispose();
        _conn.Dispose();
    }

    private readonly InMemoryRunEventBus _events = new();
    private readonly WorkerIdentity _worker = new();

    private IncidentWorkflow Workflow(IAgentsClient agents, int maxRevisions = 2, bool approval = true, WorkerIdentity? worker = null) =>
        new(_db, agents, _events, worker ?? _worker, TimeProvider.System,
            Options.Create(new WorkflowOptions { MaxRevisions = maxRevisions, RequireApprovalForHighRisk = approval }),
            NullLogger<IncidentWorkflow>.Instance);

    private async Task<IncidentRun> Execute(FakeAgentsClient agents, int maxRevisions = 2, bool approval = true)
    {
        var run = new IncidentRun { Title = "Queue grows", Description = "250k ready messages", Severity = "high" };
        _db.Runs.Add(run);
        await _db.SaveChangesAsync();
        await Workflow(agents, maxRevisions, approval).ExecuteAsync(run.Id, CancellationToken.None);
        _db.ChangeTracker.Clear();
        return await _db.Runs.Include(r => r.Steps).Include(r => r.Approvals).AsNoTracking().SingleAsync(r => r.Id == run.Id);
    }

    [Fact]
    public async Task Approved_on_first_draft_completes_in_five_steps()
    {
        var agents = new FakeAgentsClient(true);
        var run = await Execute(agents);

        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.Equal(0, run.Revisions);
        Assert.Equal(["planner", "researcher", "investigator", "responder", "reviewer"], run.Steps.OrderBy(s => s.Sequence).Select(s => s.Agent));
        Assert.Equal("deploy", agents.SeenInvestigation?.ConfirmedTopic); // the investigation reaches the responder
        Assert.NotNull(run.FinalProposalJson);
        Assert.NotNull(run.CompletedAt);
        Assert.Null(run.LeaseOwner);
    }

    [Fact]
    public async Task Reviewer_feedback_is_passed_to_the_next_responder_round()
    {
        var agents = new FakeAgentsClient(false, true);
        var run = await Execute(agents);

        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.Equal(1, run.Revisions);
        Assert.Equal(7, run.Steps.Count);
        Assert.Equal([(0, (string?)null), (1, "Add verification (round 1)")], agents.ResponderCalls);
    }

    [Fact]
    public async Task Never_approved_stops_at_max_revisions_and_asks_a_human()
    {
        var run = await Execute(new FakeAgentsClient(false, false, false, false), maxRevisions: 2);

        Assert.Equal(RunStatus.NeedsHumanReview, run.Status);
        Assert.Equal(2, run.Revisions);
        Assert.Equal(3, run.Steps.Count(s => s.Agent == "reviewer"));
        Assert.Contains("No verification step", run.FinalReviewJson);
    }

    [Fact]
    public async Task Agent_failure_marks_the_run_failed_and_records_the_step()
    {
        var run = await Execute(new FakeAgentsClient(true) { FailOn = "researcher" });

        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Contains("researcher", run.Error);
        var failed = run.Steps.Single(s => s.Agent == "researcher");
        Assert.False(failed.Succeeded);
    }

    [Fact]
    public async Task Terminal_runs_are_not_executed_again()
    {
        var run = new IncidentRun { Title = "Done", Description = "already handled", Status = RunStatus.Completed };
        _db.Runs.Add(run);
        await _db.SaveChangesAsync();
        var agents = new FakeAgentsClient(true) { FailOn = "planner" };

        await Workflow(agents).ExecuteAsync(run.Id, CancellationToken.None);

        Assert.Equal(RunStatus.Completed, (await _db.Runs.AsNoTracking().SingleAsync(r => r.Id == run.Id)).Status);
    }

    [Fact]
    public async Task High_risk_actions_wait_for_human_approval()
    {
        var run = await Execute(new FakeAgentsClient(true) { IncludeHighRiskAction = true });

        Assert.Equal(RunStatus.AwaitingApproval, run.Status);
        var approval = Assert.Single(run.Approvals);
        Assert.Equal(2, approval.ActionOrder);
        Assert.Equal(ApprovalDecision.Pending, approval.Decision);
        Assert.Null(run.CompletedAt);
        Assert.Null(run.LeaseOwner);
    }

    [Fact]
    public async Task Approval_gate_can_be_switched_off()
    {
        var run = await Execute(new FakeAgentsClient(true) { IncludeHighRiskAction = true }, approval: false);
        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.Empty(run.Approvals);
    }

    [Fact]
    public async Task A_run_leased_by_another_live_worker_is_not_executed_twice()
    {
        var run = new IncidentRun
        {
            Title = "Busy", Description = "owned elsewhere", Status = RunStatus.Researching,
            LeaseOwner = Guid.NewGuid(), LeaseExpiresAt = DateTime.UtcNow.AddMinutes(3),
        };
        _db.Runs.Add(run);
        await _db.SaveChangesAsync();

        await Assert.ThrowsAsync<RunBusyException>(() => Workflow(new FakeAgentsClient(true)).ExecuteAsync(run.Id, CancellationToken.None));
    }

    [Fact]
    public async Task An_expired_lease_is_taken_over_and_the_run_restarts_from_scratch()
    {
        var run = new IncidentRun
        {
            Title = "Crashed", Description = "worker died", Status = RunStatus.Reviewing,
            LeaseOwner = Guid.NewGuid(), LeaseExpiresAt = DateTime.UtcNow.AddMinutes(-1),
            Steps = [new RunStep { Agent = "planner", Sequence = 1, Succeeded = true }],
        };
        _db.Runs.Add(run);
        await _db.SaveChangesAsync();

        await Workflow(new FakeAgentsClient(true)).ExecuteAsync(run.Id, CancellationToken.None);

        _db.ChangeTracker.Clear();
        var done = await _db.Runs.Include(r => r.Steps).SingleAsync(r => r.Id == run.Id);
        Assert.Equal(RunStatus.Completed, done.Status);
        Assert.Equal(5, done.Steps.Count);
        Assert.Equal(1, done.Steps.Min(s => s.Sequence));
    }

    [Fact]
    public async Task Progress_is_published_as_events()
    {
        var run = new IncidentRun { Title = "Events", Description = "watch me" };
        _db.Runs.Add(run);
        await _db.SaveChangesAsync();
        using var sub = _events.Subscribe(run.Id, out var reader);

        await Workflow(new FakeAgentsClient(true)).ExecuteAsync(run.Id, CancellationToken.None);

        var received = new List<RunEvent>();
        while (reader.TryRead(out var e)) received.Add(e);
        Assert.Equal(5, received.Count(e => e.Type == "step_completed"));
        Assert.Equal("status", received[^1].Type);
        Assert.Contains("Completed", Json.Serialize(received[^1].Data), StringComparison.OrdinalIgnoreCase);
    }
}
