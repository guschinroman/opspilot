using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace OpsPilot.Api.Agents;

public sealed class AgentsHealthCheck(IHttpClientFactory factory) : IHealthCheck
{
    public const string ClientName = "agents-health";

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        try
        {
            using var resp = await factory.CreateClient(ClientName).GetAsync("/health", ct);
            return resp.IsSuccessStatusCode
                ? HealthCheckResult.Healthy("agents service is up")
                : HealthCheckResult.Unhealthy($"agents service returned {(int)resp.StatusCode}");
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy("agents service is unreachable", ex);
        }
    }
}
