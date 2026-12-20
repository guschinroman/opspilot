namespace OpsPilot.InfraMcp.Simulation;

/// <summary>A metric over the last hour: a baseline that changes at some point (step or ramp).</summary>
public sealed record MetricProfile(string Name, string Unit, double Baseline, double? ChangedTo = null, int ChangedMinutesAgo = 0, bool Ramp = false)
{
    public double ValueAt(int minutesAgo)
    {
        if (ChangedTo is null || minutesAgo > ChangedMinutesAgo) return Baseline;
        if (!Ramp || ChangedMinutesAgo == 0) return ChangedTo.Value;
        var progress = (ChangedMinutesAgo - minutesAgo) / (double)ChangedMinutesAgo;
        return Baseline + (ChangedTo.Value - Baseline) * progress;
    }
}

public sealed record LogEntry(int MinutesAgo, string Level, string Message);
public sealed record DeployEntry(int MinutesAgo, string Version, string Author, string Summary);
public sealed record QueueState(string Name, string Service, int Consumers, double PublishRate, MetricProfile Depth, MetricProfile AckRate, int RedeliveredLast5Min);
public sealed record DbState(int MaxConnections, int Active, int Idle, int IdleInTransaction, int OldestTransactionMinutes, string? LongestQuery);

public sealed record ServiceState(
    string Name,
    string Team,
    string Health,
    IReadOnlyList<MetricProfile> Metrics,
    IReadOnlyList<LogEntry> Logs,
    IReadOnlyList<DeployEntry> Deploys,
    DbState? Database = null);

/// <summary>
/// A small, deterministic fake production environment. Every service has one realistic fault
/// (or none), so agents can investigate with real tool calls and evals have stable answers.
/// All times are relative to "now".
/// </summary>
public sealed class InfraWorld
{
    public IReadOnlyList<ServiceState> Services { get; }
    public IReadOnlyList<QueueState> Queues { get; }

    public InfraWorld(IReadOnlyList<ServiceState> services, IReadOnlyList<QueueState> queues)
    {
        Services = services;
        Queues = queues;
    }

    public ServiceState? Find(string name) =>
        Services.FirstOrDefault(s => string.Equals(s.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));

    public static InfraWorld Default() => new(
    [
        new("order-processor", "orders", "degraded",
        [
            new("cpu_pct", "%", 22, 9, 55),
            new("memory_mb", "MB", 410),
            new("error_rate_pct", "%", 0.1, 31, 55),
            new("p95_ms", "ms", 120),
        ],
        [
            new(54, "ERROR", "Failed to handle message OrderCreated: System.Text.Json.JsonException: The JSON value could not be converted to System.Decimal. Path: $.amount"),
            new(54, "WARN", "Message 7f3c... nacked with requeue=true (attempt 1)"),
            new(30, "ERROR", "Failed to handle message OrderCreated: System.Text.Json.JsonException: The JSON value could not be converted to System.Decimal. Path: $.amount"),
            new(30, "WARN", "Message 7f3c... nacked with requeue=true (attempt 412)"),
            new(2, "ERROR", "Failed to handle message OrderCreated: System.Text.Json.JsonException: The JSON value could not be converted to System.Decimal. Path: $.amount"),
        ],
        [
            new(55, "2.14.0", "ci-bot", "Order contracts v3: amount is now an object {value, currency}"),
            new(60 * 26, "2.13.2", "ci-bot", "Bump dependencies"),
        ]),

        new("order-api", "orders", "healthy",
        [
            new("cpu_pct", "%", 31), new("memory_mb", "MB", 520), new("error_rate_pct", "%", 0.2), new("p95_ms", "ms", 95),
        ],
        [new(10, "INFO", "Published OrderCreated (contract v3)")],
        [new(57, "5.2.0", "ci-bot", "Publish OrderCreated with contract v3")]),

        new("checkout-api", "payments", "degraded",
        [
            new("cpu_pct", "%", 35, 28, 40),
            new("memory_mb", "MB", 700),
            new("error_rate_pct", "%", 0.3, 8.2, 40, Ramp: true),
            new("p95_ms", "ms", 180, 5200, 40, Ramp: true),
            new("db_active_connections", "count", 35, 100, 40, Ramp: true),
        ],
        [
            new(38, "WARN", "Npgsql: connection pool is 90% used (90/100)"),
            new(35, "ERROR", "Npgsql.NpgsqlException: The connection pool has been exhausted, either raise 'Max Pool Size' (currently 100) or 'Timeout' (currently 15 seconds)"),
            new(20, "ERROR", "Request POST /checkout failed: 502 upstream timed out (gateway)"),
            new(3, "ERROR", "Npgsql.NpgsqlException: The connection pool has been exhausted, either raise 'Max Pool Size' (currently 100) or 'Timeout' (currently 15 seconds)"),
        ],
        [new(60 * 72, "3.8.1", "ci-bot", "Add promo-code validation")],
        new DbState(100, 37, 0, 63, 41, "UPDATE carts SET status = 'locked' WHERE id = $1 (open transaction, no COMMIT)")),

        new("search-api", "discovery", "degraded",
        [
            new("cpu_pct", "%", 40),
            new("memory_mb", "MB", 600, 1950, 60, Ramp: true),
            new("error_rate_pct", "%", 0.1, 1.4, 15),
            new("restarts", "count", 0, 4, 45, Ramp: true),
        ],
        [
            new(44, "WARN", "Container search-api-7d9 terminated: OOMKilled (exit code 137)"),
            new(21, "WARN", "Container search-api-4kq terminated: OOMKilled (exit code 137)"),
            new(8, "INFO", "In-memory query cache size: 1.8 GB (entries: 4,912,330)"),
        ],
        [new(60 * 30, "1.22.0", "ci-bot", "Cache search results in memory (no eviction yet)")]),

        new("reports-worker", "analytics", "degraded",
        [
            new("cpu_pct", "%", 15), new("memory_mb", "MB", 300),
            new("disk_used_pct", "%", 81, 97, 60, Ramp: true),
            new("error_rate_pct", "%", 0, 12, 10),
        ],
        [
            new(9, "ERROR", "IOException: No space left on device : '/var/log/reports/export-2026.log'"),
            new(5, "WARN", "Log file /var/log/reports/debug.log is 41 GB"),
        ],
        [new(60 * 5, "0.9.3", "ci-bot", "Enable DEBUG logging for exports")]),

        new("web-gateway", "platform", "warning",
        [
            new("cpu_pct", "%", 18), new("error_rate_pct", "%", 0.1), new("cert_days_left", "days", 2),
        ],
        [new(15, "WARN", "certbot renew: failed to renew certificate for shop.example.com (DNS challenge timeout)")],
        [new(60 * 24 * 12, "1.25.4", "ops", "nginx 1.25.4")]),

        new("billing-api", "payments", "degraded",
        [
            new("cpu_pct", "%", 30, 96, 20), new("memory_mb", "MB", 800),
            new("error_rate_pct", "%", 0.1, 0.4, 20), new("p95_ms", "ms", 140, 1900, 20),
        ],
        [new(18, "WARN", "Thread pool starvation detected: 312 work items queued")],
        [new(21, "4.0.0", "ci-bot", "Switch invoice PDF rendering to synchronous mode")]),

        new("notification-service", "platform", "healthy",
        [new("cpu_pct", "%", 12), new("memory_mb", "MB", 250), new("error_rate_pct", "%", 0.05), new("p95_ms", "ms", 60)],
        [new(30, "INFO", "Sent 1,204 emails in the last 5 minutes")],
        [new(60 * 24 * 3, "2.3.0", "ci-bot", "Retry policy for SMTP")]),
    ],
    [
        new("order-events", "order-processor", 4, 1200,
            new MetricProfile("ready_messages", "count", 300, 250_000, 55, Ramp: true),
            new MetricProfile("ack_rate", "msg/s", 1200, 0, 55), 9_800),
        new("notifications", "notification-service", 2, 80,
            new MetricProfile("ready_messages", "count", 12),
            new MetricProfile("ack_rate", "msg/s", 80), 0),
    ]);
}
