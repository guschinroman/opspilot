using System.ComponentModel;
using ModelContextProtocol.Server;
using OpsPilot.InfraMcp.Simulation;

namespace OpsPilot.InfraMcp.Tools;

/// <summary>Read-only observability tools exposed over MCP. Agents can look, never touch:
/// nothing here changes the environment, so a confused model cannot break production.</summary>
[McpServerToolType]
public sealed class InfraTools(InfraWorld world)
{
    private static readonly int[] Points = [60, 55, 50, 45, 40, 35, 30, 25, 20, 15, 10, 5, 0];

    [McpServerTool(Name = "list_services", ReadOnly = true, Idempotent = true)]
    [Description("List all services with their owner team and current health (healthy, warning, degraded).")]
    public object ListServices() =>
        world.Services.Select(s => new { s.Name, s.Team, s.Health });

    [McpServerTool(Name = "get_metrics", ReadOnly = true, Idempotent = true)]
    [Description("Metrics of a service for the last 60 minutes, one point every 5 minutes. " +
                 "Common metrics: cpu_pct, memory_mb, error_rate_pct, p95_ms; some services also have " +
                 "db_active_connections, disk_used_pct, restarts or cert_days_left.")]
    public object GetMetrics(
        [Description("Service name, for example checkout-api")] string service,
        [Description("Optional metric name; all metrics when empty")] string? metric = null)
    {
        var s = world.Find(service);
        if (s is null) return NotFound(service);
        var metrics = s.Metrics.Where(m => string.IsNullOrWhiteSpace(metric) || m.Name.Equals(metric, StringComparison.OrdinalIgnoreCase));
        return new
        {
            service = s.Name,
            metrics = metrics.Select(m => new
            {
                name = m.Name,
                unit = m.Unit,
                current = Math.Round(m.ValueAt(0), 1),
                hour_ago = Math.Round(m.ValueAt(60), 1),
                changed_minutes_ago = m.ChangedTo is null ? (int?)null : m.ChangedMinutesAgo,
                series = Points.Select(p => new { minutes_ago = p, value = Math.Round(m.ValueAt(p), 1) }),
            }),
        };
    }

    [McpServerTool(Name = "search_logs", ReadOnly = true, Idempotent = true)]
    [Description("Recent log lines of a service (last 60 minutes), newest first. Filter by text and/or level.")]
    public object SearchLogs(
        [Description("Service name")] string service,
        [Description("Optional text to search for, case-insensitive")] string? query = null,
        [Description("Optional level: ERROR, WARN or INFO")] string? level = null)
    {
        var s = world.Find(service);
        if (s is null) return NotFound(service);
        var lines = s.Logs
            .Where(l => string.IsNullOrWhiteSpace(level) || l.Level.Equals(level, StringComparison.OrdinalIgnoreCase))
            .Where(l => string.IsNullOrWhiteSpace(query) || l.Message.Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderBy(l => l.MinutesAgo)
            .Select(l => new { minutes_ago = l.MinutesAgo, level = l.Level, message = l.Message });
        return new { service = s.Name, lines };
    }

    [McpServerTool(Name = "get_recent_deploys", ReadOnly = true, Idempotent = true)]
    [Description("Deploys of a service in the last N hours with version and change summary.")]
    public object GetRecentDeploys(
        [Description("Service name")] string service,
        [Description("Look-back window in hours, default 24")] int hours = 24)
    {
        var s = world.Find(service);
        if (s is null) return NotFound(service);
        var deploys = s.Deploys.Where(d => d.MinutesAgo <= hours * 60).OrderBy(d => d.MinutesAgo)
            .Select(d => new { minutes_ago = d.MinutesAgo, version = d.Version, author = d.Author, summary = d.Summary });
        var last = s.Deploys.MinBy(d => d.MinutesAgo);
        return new { service = s.Name, window_hours = hours, deploys, last_deploy_minutes_ago = last?.MinutesAgo };
    }

    [McpServerTool(Name = "get_queue_stats", ReadOnly = true, Idempotent = true)]
    [Description("Message broker queues: depth, consumers, publish and ack rates, redeliveries. Optionally filter by queue or consuming service.")]
    public object GetQueueStats([Description("Optional queue name or consuming service name")] string? name = null)
    {
        var queues = world.Queues.Where(q => string.IsNullOrWhiteSpace(name)
            || q.Name.Equals(name, StringComparison.OrdinalIgnoreCase) || q.Service.Equals(name, StringComparison.OrdinalIgnoreCase));
        return queues.Select(q => new
        {
            queue = q.Name,
            consumer_service = q.Service,
            consumers = q.Consumers,
            ready_messages = (int)q.Depth.ValueAt(0),
            ready_messages_hour_ago = (int)q.Depth.ValueAt(60),
            publish_rate = q.PublishRate,
            ack_rate = q.AckRate.ValueAt(0),
            redelivered_last_5_min = q.RedeliveredLast5Min,
        });
    }

    [McpServerTool(Name = "get_db_connections", ReadOnly = true, Idempotent = true)]
    [Description("PostgreSQL connection usage of a service's database: active, idle, idle in transaction, oldest open transaction.")]
    public object GetDbConnections([Description("Service name")] string service)
    {
        var s = world.Find(service);
        if (s is null) return NotFound(service);
        if (s.Database is null) return new { service = s.Name, error = "This service has no database." };
        var d = s.Database;
        return new
        {
            service = s.Name,
            max_connections = d.MaxConnections,
            active = d.Active,
            idle = d.Idle,
            idle_in_transaction = d.IdleInTransaction,
            used_pct = Math.Round(100.0 * (d.Active + d.Idle + d.IdleInTransaction) / d.MaxConnections, 1),
            oldest_transaction_minutes = d.OldestTransactionMinutes,
            longest_query = d.LongestQuery,
        };
    }

    private object NotFound(string service) => new
    {
        error = $"Unknown service '{service}'.",
        known_services = world.Services.Select(s => s.Name),
    };
}
