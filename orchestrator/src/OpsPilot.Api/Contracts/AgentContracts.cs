using System.Text.Json;

namespace OpsPilot.Api.Contracts;

// Wire contracts of the Python agents service (snake_case JSON). Keep in sync with agents/app/schemas.py.

public sealed record Incident(string Title, string Description, string? Service, string Severity);

public sealed record AgentMeta(
    string Agent, string Model, bool Mock, int LatencyMs, int? PromptTokens = null, int? CompletionTokens = null);

public sealed record PlanStep(string Id, string Goal, string Query);

public sealed record Plan(string Summary, IReadOnlyList<string> Hypotheses, IReadOnlyList<PlanStep> Steps, AgentMeta? Meta = null);

public sealed record Source(string DocId, string Title, double Score, string Snippet);

public sealed record Finding(string StepId, string Query, IReadOnlyList<Source> Sources, string Notes);

public sealed record ResearchResult(IReadOnlyList<Finding> Findings, AgentMeta? Meta = null);

public sealed record ToolCall(string Tool, JsonElement? Arguments, bool Ok, int DurationMs, string? ResultPreview);

public sealed record Evidence(string? Topic, string Observation, string? Tool);

public sealed record RuledOut(string Topic, string Reason);

public sealed record Investigation(
    string Conclusion,
    string? ConfirmedTopic,
    IReadOnlyList<Evidence> Evidence,
    IReadOnlyList<RuledOut> RuledOut,
    string? Service = null,
    bool Skipped = false,
    IReadOnlyList<ToolCall>? ToolCalls = null,
    AgentMeta? Meta = null);

public sealed record ProposedAction(
    int Order, string Kind, string Title, string? Command, string Risk, string? Rollback, string? Source);

public sealed record Proposal(
    string RootCauseHypothesis, IReadOnlyList<ProposedAction> Actions, string StatusUpdate, AgentMeta? Meta = null);

public sealed record Review(bool Approved, int Score, IReadOnlyList<string> Issues, string Feedback, AgentMeta? Meta = null);

// Request bodies
public sealed record PlannerRequest(Incident Incident);
public sealed record ResearcherRequest(Incident Incident, Plan Plan);
public sealed record InvestigatorRequest(Incident Incident, Plan Plan, IReadOnlyList<Finding> Findings);
public sealed record ResponderRequest(
    Incident Incident, Plan Plan, IReadOnlyList<Finding> Findings, Investigation? Investigation, string? Feedback, int Revision);
public sealed record ReviewerRequest(Incident Incident, IReadOnlyList<Finding> Findings, Investigation? Investigation, Proposal Proposal);
