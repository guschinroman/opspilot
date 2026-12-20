using OpsPilot.Api.Agents;
using OpsPilot.Api.Contracts;

namespace OpsPilot.Api.Tests;

/// <summary>Scripted agents: the reviewer returns the given verdicts in order.</summary>
public sealed class FakeAgentsClient(params bool[] reviewVerdicts) : IAgentsClient
{
    private int _reviews;
    public List<(int Revision, string? Feedback)> ResponderCalls { get; } = [];
    public string? FailOn { get; set; }

    private static readonly IReadOnlyList<Finding> Findings =
        [new("s1", "queue backlog", [new Source("queue-backlog", "Message queue backlog growing", 12.3, "...")], "Best match")];

    public Task<Plan> PlanAsync(Incident incident, CancellationToken ct) => Run("planner", () =>
        new Plan("summary", ["Consumers cannot keep up"], [new PlanStep("s1", "Check queue", "queue backlog")]));

    public Task<ResearchResult> ResearchAsync(Incident incident, Plan plan, CancellationToken ct) => Run("researcher", () =>
        new ResearchResult(Findings));

    public bool IncludeHighRiskAction { get; set; }
    public Investigation? SeenInvestigation { get; private set; }

    public Task<Investigation> InvestigateAsync(Incident incident, Plan plan, IReadOnlyList<Finding> findings, CancellationToken ct) =>
        Run("investigator", () => new Investigation(
            "Deploy 2.14.0 broke the consumers", "deploy",
            [new Evidence("deploy", "Deploy 2.14.0 55 min ago", "get_recent_deploys")],
            [], "order-processor", false,
            [new ToolCall("get_recent_deploys", null, true, 3, "{}")]));

    public Task<Proposal> RespondAsync(AgentContext ctx, string? feedback, int revision, CancellationToken ct) =>
        Run("responder", () =>
        {
            ResponderCalls.Add((revision, feedback));
            SeenInvestigation = ctx.Investigation;
            List<ProposedAction> actions =
                [new ProposedAction(1, "mitigation", "Scale out consumers", "kubectl scale deploy/c --replicas=4", "medium", null, "queue-backlog")];
            if (IncludeHighRiskAction)
                actions.Add(new ProposedAction(2, "mitigation", "Purge the queue", "rabbitmqctl purge_queue q", "high", "Replay from DLQ", "queue-backlog"));
            return new Proposal("Consumers cannot keep up", actions, "We are on it.");
        });

    public Task<Review> ReviewAsync(AgentContext ctx, Proposal proposal, CancellationToken ct) => Run("reviewer", () =>
    {
        var approved = _reviews < reviewVerdicts.Length ? reviewVerdicts[_reviews] : true;
        _reviews++;
        return approved
            ? new Review(true, 9, [], "Looks good")
            : new Review(false, 4, ["No verification step"], $"Add verification (round {_reviews})");
    });

    private Task<T> Run<T>(string agent, Func<T> f) =>
        FailOn == agent ? throw new AgentCallException(agent, "HTTP 502: llm_error") : Task.FromResult(f());
}
