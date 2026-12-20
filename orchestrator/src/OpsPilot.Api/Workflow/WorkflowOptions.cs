namespace OpsPilot.Api.Workflow;

public sealed class WorkflowOptions
{
    public const string Section = "Workflow";

    /// <summary>How many times the Responder may revise its plan after Reviewer feedback.</summary>
    public int MaxRevisions { get; set; } = 2;

    /// <summary>How many incidents are processed in parallel by this instance.</summary>
    public int Workers { get; set; } = 2;

    /// <summary>Stop before high-risk actions (purge, delete, rollback...) until a human approves them.</summary>
    public bool RequireApprovalForHighRisk { get; set; } = true;
}
