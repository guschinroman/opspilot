namespace OpsPilot.Api.Domain;

public enum RunStatus
{
    Queued,
    Planning,
    Researching,
    Investigating,
    Responding,
    Reviewing,
    AwaitingApproval,
    Completed,
    NeedsHumanReview,
    Failed,
}

public static class RunStatusExtensions
{
    public static bool IsTerminal(this RunStatus s) =>
        s is RunStatus.Completed or RunStatus.NeedsHumanReview or RunStatus.Failed;

    /// <summary>The agents are working on it (or should be): a worker owns the run.</summary>
    public static bool IsInProgress(this RunStatus s) =>
        s is RunStatus.Queued or RunStatus.Planning or RunStatus.Researching or RunStatus.Investigating
            or RunStatus.Responding or RunStatus.Reviewing;
}

public class IncidentRun
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string Title { get; set; }
    public required string Description { get; set; }
    public string? Service { get; set; }
    public string Severity { get; set; } = "medium";

    public RunStatus Status { get; set; } = RunStatus.Queued;
    public int Revisions { get; set; }
    public string? Error { get; set; }

    /// <summary>JSON of the last proposal and review (the "answer" of the run).</summary>
    public string? FinalProposalJson { get; set; }
    public string? FinalReviewJson { get; set; }

    /// <summary>Lease-based ownership: only the worker holding a live lease may execute the run.
    /// A crashed worker's lease simply expires, so the run can be picked up again.</summary>
    public Guid? LeaseOwner { get; set; }
    public DateTime? LeaseExpiresAt { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedAt { get; set; }

    public List<RunStep> Steps { get; set; } = [];
    public List<ActionApproval> Approvals { get; set; } = [];
}

public enum ApprovalDecision
{
    Pending,
    Approved,
    Rejected,
}

/// <summary>A high-risk action that a human must approve before anyone runs it.</summary>
public class ActionApproval
{
    public long Id { get; set; }
    public Guid RunId { get; set; }
    public int ActionOrder { get; set; }
    public required string Title { get; set; }
    public string? Command { get; set; }
    public string? Rollback { get; set; }
    public ApprovalDecision Decision { get; set; } = ApprovalDecision.Pending;
    public string? DecidedBy { get; set; }
    public string? Comment { get; set; }
    public DateTime? DecidedAt { get; set; }
}

/// <summary>Transactional outbox: a message is stored in the same transaction as the state change
/// and published afterwards, so a crash can never lose or invent a run.</summary>
public class OutboxMessage
{
    public long Id { get; set; }
    public required string Type { get; set; }
    public required string Payload { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? PublishedAt { get; set; }
    public int Attempts { get; set; }
    public string? LastError { get; set; }
}

/// <summary>One agent call: an audit trail of who said what, how long it took, which model.</summary>
public class RunStep
{
    public long Id { get; set; }
    public Guid RunId { get; set; }
    public int Sequence { get; set; }
    public required string Agent { get; set; }
    public int Revision { get; set; }
    public bool Succeeded { get; set; }
    public long DurationMs { get; set; }
    public DateTime StartedAt { get; set; }
    public string? OutputJson { get; set; }
}
