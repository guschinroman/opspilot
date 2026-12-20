using System.Net.Http.Json;
using System.Text.Json;
using OpsPilot.Api.Contracts;

namespace OpsPilot.Api.Agents;

public interface IAgentsClient
{
    Task<Plan> PlanAsync(Incident incident, CancellationToken ct);
    Task<ResearchResult> ResearchAsync(Incident incident, Plan plan, CancellationToken ct);
    Task<Investigation> InvestigateAsync(Incident incident, Plan plan, IReadOnlyList<Finding> findings, CancellationToken ct);
    Task<Proposal> RespondAsync(AgentContext ctx, string? feedback, int revision, CancellationToken ct);
    Task<Review> ReviewAsync(AgentContext ctx, Proposal proposal, CancellationToken ct);
}

/// <summary>What the Responder and Reviewer know about the incident so far.</summary>
public sealed record AgentContext(Incident Incident, Plan Plan, IReadOnlyList<Finding> Findings, Investigation? Investigation);

public sealed class AgentsOptions
{
    public const string Section = "Agents";
    public string BaseUrl { get; set; } = "http://localhost:8000";

    /// <summary>"http" (default) or "rabbitmq" (request/reply over the broker).</summary>
    public string Transport { get; set; } = "http";

    /// <summary>How long to wait for one agent reply over RabbitMQ.</summary>
    public int TimeoutSeconds { get; set; } = 180;

    public bool UseRabbitMq => Transport.Equals("rabbitmq", StringComparison.OrdinalIgnoreCase);
}

public sealed class AgentCallException(string agent, string message, Exception? inner = null)
    : Exception($"Agent '{agent}' failed: {message}", inner)
{
    public string Agent { get; } = agent;
}

/// <summary>Typed HttpClient. Retries, timeouts and circuit breaking come from the resilience pipeline in Program.cs.</summary>
public sealed class AgentsClient(HttpClient http) : IAgentsClient
{
    public Task<Plan> PlanAsync(Incident incident, CancellationToken ct) =>
        PostAsync<Plan>("planner", new PlannerRequest(incident), ct);

    public Task<ResearchResult> ResearchAsync(Incident incident, Plan plan, CancellationToken ct) =>
        PostAsync<ResearchResult>("researcher", new ResearcherRequest(incident, plan with { Meta = null }), ct);

    public Task<Investigation> InvestigateAsync(Incident incident, Plan plan, IReadOnlyList<Finding> findings, CancellationToken ct) =>
        PostAsync<Investigation>("investigator", new InvestigatorRequest(incident, plan with { Meta = null }, findings), ct);

    public Task<Proposal> RespondAsync(AgentContext ctx, string? feedback, int revision, CancellationToken ct) =>
        PostAsync<Proposal>("responder", new ResponderRequest(
            ctx.Incident, ctx.Plan with { Meta = null }, ctx.Findings, ctx.Investigation, feedback, revision), ct);

    public Task<Review> ReviewAsync(AgentContext ctx, Proposal proposal, CancellationToken ct) =>
        PostAsync<Review>("reviewer", new ReviewerRequest(
            ctx.Incident, ctx.Findings, ctx.Investigation, proposal with { Meta = null }), ct);

    private async Task<T> PostAsync<T>(string agent, object body, CancellationToken ct)
    {
        try
        {
            using var resp = await http.PostAsJsonAsync($"/agents/{agent}", body, Json.Options, ct);
            if (!resp.IsSuccessStatusCode)
            {
                var text = await resp.Content.ReadAsStringAsync(ct);
                throw new AgentCallException(agent, $"HTTP {(int)resp.StatusCode}: {Truncate(text, 300)}");
            }
            return await resp.Content.ReadFromJsonAsync<T>(Json.Options, ct)
                   ?? throw new AgentCallException(agent, "empty response");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            throw new AgentCallException(agent, ex.Message, ex);
        }
    }

    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n] + "...";
}
